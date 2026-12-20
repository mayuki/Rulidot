import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.media.Image;
import android.media.ImageReader;
import android.net.LocalSocket;
import android.net.LocalSocketAddress;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;

import java.io.BufferedReader;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.RandomAccessFile;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;

// Runs once in the disposable API 34 guest, with app_process and no Activity.
// The virtual display mirrors the default display's layer stack. No secure
// content is requested. The frame buffer stays in guest tmpfs.
public final class LiveDisplay implements ImageReader.OnImageAvailableListener, Runnable {
    private ImageReader reader;
    private static final int WIDTH = 720, HEIGHT = 1280;
    private static final int ROW = WIDTH * 4;

    private final Class<?> sc = Class.forName("android.view.SurfaceControl");
    private final Class<?> inputManager = Class.forName("android.hardware.input.InputManagerGlobal");
    private final Object manager = inputManager.getMethod("getInstance").invoke(null);
    private final Method inject = inputManager.getMethod("injectInputEvent", InputEvent.class, int.class);
    private final Method interactive = Class.forName("android.os.IPowerManager").getMethod("isInteractive");
    private final Object power;
    private long down;
    private ByteBuffer frame;
    private boolean ready = true;
    // In layer mode each display buffer has an opaque background and an
    // optional UI plane. Keep the image acquired until the host copies them.
    private static final int BYTES = ROW * HEIGHT, SLOTS = 4;
    private static final int TABLE = (1 + 2 * SLOTS) * BYTES;
    private Image held;
    private Method hardwareBuffer, bufferId;

    private int layerSlot(Image image) {
        if (hardwareBuffer == null) return -1;
        try (AutoCloseable buffer = (AutoCloseable) hardwareBuffer.invoke(image)) {
            long id = (long) bufferId.invoke(buffer);
            for (int i = 0; i < SLOTS; i++) {
                int offset = TABLE + i * 16;
                if (frame.getLong(offset) == id && frame.getInt(offset + 8) != 0) return i;
            }
            return -1;
        } catch (Exception e) {
            throw new IllegalStateException("Cannot identify Android display buffer", e);
        }
    }

    private final int keyboardUid;

    private LiveDisplay(int keyboardUid) throws Exception {
        this.keyboardUid = keyboardUid;
        IBinder binder = (IBinder) Class.forName("android.os.ServiceManager")
                .getMethod("getService", String.class).invoke(null, "power");
        power = Class.forName("android.os.IPowerManager$Stub").getMethod("asInterface", IBinder.class)
                .invoke(null, binder);
    }

    // Only send text after verifying the peer is the keyboard installed by
    // this guest. A new socket also handles IME process restarts.
    private String edit(String command, String text) {
        if (keyboardUid == 0) return "";
        try (LocalSocket socket = new LocalSocket()) {
            try {
                socket.connect(new LocalSocketAddress("rulidot.keyboard"));
            } catch (IOException noEditor) {
                return ""; // The IME may not have started yet. Basic hardware keys still work.
            }
            if (socket.getPeerCredentials().getUid() != keyboardUid) return null;
            socket.setSoTimeout(1500);
            DataOutputStream out = new DataOutputStream(socket.getOutputStream());
            out.writeUTF(command);
            out.writeUTF(text);
            return new DataInputStream(socket.getInputStream()).readUTF();
        } catch (IOException unavailable) {
            // A missing response is ambiguous. Never replay a possible commit.
            return null;
        }
    }

    private void text(String payload) throws Exception {
        String value = new String(Base64.decode(payload, Base64.NO_WRAP), StandardCharsets.UTF_8);
        if (value.isEmpty() || value.length() > 16384) return;
        String result = edit("TEXT", value);
        if ("".equals(result) && value.length() <= 2) {
            // Physical shortcuts and type-to-search can work without an editor.
            KeyEvent[] keys = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD)
                    .getEvents(value.toCharArray());
            if (keys != null) for (KeyEvent event : keys) send(event);
        }
    }

    private void scroll(long now, float x, float y, float dx, float dy) throws Exception {
        MotionEvent.PointerProperties pointer = new MotionEvent.PointerProperties();
        pointer.id = 0;
        pointer.toolType = MotionEvent.TOOL_TYPE_MOUSE;
        MotionEvent.PointerCoords coords = new MotionEvent.PointerCoords();
        coords.x = x;
        coords.y = y;
        coords.setAxisValue(MotionEvent.AXIS_HSCROLL, dx);
        coords.setAxisValue(MotionEvent.AXIS_VSCROLL, dy);
        MotionEvent event = MotionEvent.obtain(now, now, MotionEvent.ACTION_SCROLL, 1,
                new MotionEvent.PointerProperties[] { pointer }, new MotionEvent.PointerCoords[] { coords },
                0, 0, 1, 1, -1, 0, InputDevice.SOURCE_MOUSE, 0);
        try { send(event); } finally { event.recycle(); }
    }

    private IBinder mirror(Surface surface) throws Exception {
        IBinder display = (IBinder) sc.getMethod("createDisplay", String.class, boolean.class)
                .invoke(null, "Rulidot", false);
        Rect bounds = new Rect(0, 0, WIDTH, HEIGHT);
        sc.getMethod("openTransaction").invoke(null);
        try {
            sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, display, surface);
            sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class)
                    .invoke(null, display, 0, bounds, bounds);
            sc.getMethod("setDisplayLayerStack", IBinder.class, int.class).invoke(null, display, 0);
        } finally {
            sc.getMethod("closeTransaction").invoke(null);
        }
        return display;
    }

    // The host reads a single buffer through kwshm and returns NEXT only
    // when it is finished. Both callbacks run on the same HandlerThread.
    // On NEXT acquire the newest queued image, discarding older frames.
    @Override
    public void onImageAvailable(ImageReader reader) {
        if (!ready) return;
        Image image = reader.acquireLatestImage();
        if (image == null) return;
        try {
            Image.Plane plane = image.getPlanes()[0];
            int stride = plane.getRowStride();
            if (plane.getPixelStride() != 4 || stride < ROW)
                throw new IllegalStateException("Unexpected pixel layout");
            ByteBuffer src = plane.getBuffer();
            int slot = layerSlot(image);
            int rows = slot < 0 ? HEIGHT : frame.getInt(TABLE + slot * 16 + 12);
            if (rows < 0 || rows > HEIGHT) throw new IllegalStateException("Invalid overlay height");
            frame.clear();
            if (stride == ROW) {
                src.limit(ROW * rows);
                frame.put(src);
            } else {
                for (int y = 0; y < rows; y++) {
                    src.limit(y * stride + ROW);
                    src.position(y * stride);
                    frame.put(src);
                }
            }
            int planes = slot < 0 ? 0 : frame.getInt(TABLE + slot * 16 + 8);
            if (slot >= 0) {
                frame.putInt(TABLE + slot * 16 + 8, 0);
                held = image;
            }
            ready = false;
            System.out.println(slot < 0 ? "RULIDOT_FRAME" : "RULIDOT_FRAME " + slot + " " + planes + " " + rows);
        } finally {
            if (held != image) image.close();
        }
    }

    private boolean send(InputEvent event) throws Exception {
        // A sleeping display may reject ordinary keys. Leave the mirror
        // and its credit loop running so the next wake key can reach it.
        boolean wait = event instanceof KeyEvent && ((KeyEvent) event).getKeyCode() != KeyEvent.KEYCODE_WAKEUP;
        return Boolean.TRUE.equals(inject.invoke(manager, event, wait ? 2 : 0));
    }

    private void input(String line) throws Exception {
        String[] args = line.split(" ");
        long now = SystemClock.uptimeMillis();
        // Synchronous key injection can block for the entire input timeout
        // while asleep, including any wake command queued behind it.
        if ((args[0].equals("KEY") || args[0].equals("TEXT")) &&
                !line.equals("KEY " + KeyEvent.KEYCODE_WAKEUP) && !Boolean.TRUE.equals(interactive.invoke(power)))
            return;
        if (args[0].equals("TEXT")) {
            text(args[1]);
            return; // Never echo typed text to logs.
        } else if (args[0].equals("COPY") || args[0].equals("CUT")) {
            String selected = edit(args[0], "");
            if (selected != null && !selected.isEmpty())
                System.out.println("RULIDOT_SELECTION " + args[1] + " " +
                        Base64.encodeToString(selected.getBytes(StandardCharsets.UTF_8), Base64.NO_WRAP));
            return;
        } else if (args[0].equals("WHEEL")) {
            scroll(now, Float.parseFloat(args[1]), Float.parseFloat(args[2]),
                    Float.parseFloat(args[3]), Float.parseFloat(args[4]));
            return;
        } else if (args[0].equals("KEY")) {
            int code = Integer.parseInt(args[1]);
            int meta = args.length > 2 ? KeyEvent.normalizeMetaState(Integer.parseInt(args[2])) : 0;
            // Keep edits on the same InputConnection as the preceding text.
            boolean enter = code == KeyEvent.KEYCODE_ENTER && meta == 0;
            boolean selectAll = code == KeyEvent.KEYCODE_A && meta == KeyEvent.META_CTRL_ON;
            if ((enter && "OK".equals(edit("ENTER", ""))) ||
                    (selectAll && "OK".equals(edit("SELECT_ALL", "")))) {
                System.out.println("Android input " + line);
                return;
            }
            boolean accepted = true;
            for (int action : new int[] { KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP }) {
                accepted &= send(new KeyEvent(now, now, action, code, 0, meta, -1, 0, 0, InputDevice.SOURCE_KEYBOARD));
            }
            if (!accepted) {
                System.out.println("Android key rejected");
                return;
            }
        } else {
            int action = Integer.parseInt(args[0]);
            int x = Integer.parseInt(args[1]), y = Integer.parseInt(args[2]);
            if (action < 0 || action > MotionEvent.ACTION_CANCEL ||
                    x < 0 || x >= WIDTH || y < 0 || y >= HEIGHT)
                throw new IllegalArgumentException("Invalid touch");
            if (action == MotionEvent.ACTION_DOWN) down = now;
            MotionEvent event = MotionEvent.obtain(down, now, action, x, y, 0);
            event.setSource(InputDevice.SOURCE_TOUCHSCREEN);
            try { if (!send(event)) return; } finally { event.recycle(); }
        }
        if (!line.startsWith("2 ")) System.out.println("Android input " + line);
    }

    @Override
    public void run() {
        if (held != null) {
            held.close();
            held = null;
        }
        ready = true;
        onImageAvailable(reader);
    }

    private void start() throws Exception {
        try (RandomAccessFile file = new RandomAccessFile("/dev/shm/android.rgba", "rw")) {
            if (file.length() != BYTES && file.length() != TABLE + SLOTS * 16)
                throw new IllegalStateException("Wrong shared buffer size");
            frame = file.getChannel().map(FileChannel.MapMode.READ_WRITE, 0, file.length())
                .order(ByteOrder.nativeOrder());
        }
        HandlerThread thread = new HandlerThread("frames");
        thread.start();
        Handler handler = new Handler(thread.getLooper());
        if (frame.capacity() > BYTES) {
            // Newer Android APIs, while retaining the API 23 DEX build.
            hardwareBuffer = Image.class.getMethod("getHardwareBuffer");
            bufferId = Class.forName("android.hardware.HardwareBuffer").getMethod("getId");
            for (int i = TABLE; i < frame.capacity(); i += 8) frame.putLong(i, 0);
            // Vendor usage bit 0 identifies only this non-secure mirror.
            reader = (ImageReader) ImageReader.class.getMethod("newInstance",
                int.class, int.class, int.class, int.class, long.class)
                .invoke(null, WIDTH, HEIGHT, PixelFormat.RGBA_8888, 3, 0x10000003L);
        } else {
            reader = ImageReader.newInstance(WIDTH, HEIGHT, PixelFormat.RGBA_8888, 3);
        }
        reader.setOnImageAvailableListener(this, handler);
        IBinder display = mirror(reader.getSurface());
        System.out.println("Rulidot keyboard " + (keyboardUid == 0 ? "keys" : "ime"));
        System.out.println("Rulidot display connected");
        try {
            BufferedReader in = new BufferedReader(new InputStreamReader(System.in));
            String line;
            while ((line = in.readLine()) != null && !line.equals("QUIT")) {
                if (line.equals("NEXT")) {
                    handler.post(this);
                } else {
                    input(line);
                }
            }
        } finally {
            sc.getMethod("destroyDisplay", IBinder.class).invoke(null, display);
            thread.quitSafely();
            thread.join();
            if (held != null) held.close();
            reader.close();
        }
    }

    public static void main(String[] args) {
        try {
            new LiveDisplay(args.length > 0 ? Integer.parseInt(args[0]) : 0).start();
        } catch (Throwable e) {
            e.printStackTrace();
            System.exit(1);
        }
    }
}

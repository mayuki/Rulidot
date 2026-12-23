import android.media.Image;
import android.media.ImageReader;
import android.net.LocalSocket;
import android.net.LocalSocketAddress;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.Message;
import android.os.SystemClock;
import android.util.Base64;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.io.BufferedReader;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.InputStreamReader;
import java.io.RandomAccessFile;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;

// Runs once in the Android guest, with app_process and no Activity.
// The virtual display mirrors the default display's layer stack. No secure
// content is requested. The frame buffer stays in guest tmpfs.
public final class LiveDisplay implements ImageReader.OnImageAvailableListener, Handler.Callback, Runnable {
    private ImageReader reader;
    private static final int WIDTH = 720, HEIGHT = 1280;
    private volatile boolean landscape;
    private boolean requestedLandscape;
    private IBinder display;
    private Handler handler;
    private Boolean awake;
    private boolean panel;

    private final DisplayPlatform platform = new DisplayPlatform();
    private final MotionEvent.PointerProperties[] finger = { new MotionEvent.PointerProperties() };
    private final MotionEvent.PointerCoords[] touch = { new MotionEvent.PointerCoords() };
    private long down;
    private ByteBuffer frame;
    private boolean ready = true;
    // In layer mode each display buffer has an opaque background and an
    // optional UI plane. Keep the image acquired until the host copies them.
    private static final int BYTES = WIDTH * HEIGHT * 4, SLOTS = 4;
    private static final int TABLE = (1 + 2 * SLOTS) * BYTES;
    private Image held;

    private int layerSlot(Image image) {
        if (landscape || frame.capacity() == BYTES) return -1;
        long id = platform.bufferId(image);
        for (int i = 0; i < SLOTS; i++) {
            int offset = TABLE + i * 16;
            if (frame.getLong(offset) == id && frame.getInt(offset + 8) != 0) return i;
        }
        return -1;
    }

    private final int keyboardUid;

    private LiveDisplay(int keyboardUid) throws Exception {
        this.keyboardUid = keyboardUid;
        finger[0].id = 0;
        finger[0].toolType = MotionEvent.TOOL_TYPE_FINGER;
        touch[0].size = 1;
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

    // The host reads a single buffer through kwshm and returns NEXT only
    // when it is finished. Both callbacks run on the same HandlerThread.
    // On NEXT acquire the newest queued image, discarding older frames.
    @Override
    public void onImageAvailable(ImageReader reader) {
        if (!ready || reader != this.reader) return;
        Image image = reader.acquireLatestImage();
        if (image == null) return;
        try {
            Image.Plane plane = image.getPlanes()[0];
            int row = image.getWidth() * 4;
            int stride = plane.getRowStride();
            if (plane.getPixelStride() != 4 || stride < row || row * image.getHeight() != BYTES)
                throw new IllegalStateException("Unexpected pixel layout");
            ByteBuffer src = plane.getBuffer();
            int slot = layerSlot(image);
            int rows = slot < 0 ? image.getHeight() : frame.getInt(TABLE + slot * 16 + 12);
            if (rows < 0 || rows > image.getHeight()) throw new IllegalStateException("Invalid overlay height");
            frame.clear();
            if (stride == row) {
                src.limit(row * rows);
                frame.put(src);
            } else {
                for (int y = 0; y < rows; y++) {
                    src.limit(y * stride + row);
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
            System.out.println(landscape ? "RULIDOT_FRAME L" : slot < 0 ? "RULIDOT_FRAME" :
                    "RULIDOT_FRAME " + slot + " " + planes + " " + rows);
        } finally {
            if (held != image) image.close();
        }
    }

    private boolean send(InputEvent event) throws Exception {
        // A sleeping display may reject ordinary keys. Leave the mirror
        // and its credit loop running so the next wake key can reach it.
        boolean wait = event instanceof KeyEvent && ((KeyEvent) event).getKeyCode() != KeyEvent.KEYCODE_WAKEUP;
        return platform.inject(event, wait);
    }

    private void input(String line) throws Exception {
        String[] args = line.split(" ");
        long now = SystemClock.uptimeMillis();
        if (line.equals("POWER") || args[0].equals("ROTATE") || args[0].equals("VOLUME")) {
            try {
                if (line.equals("POWER")) {
                    int key = platform.isInteractive() ? KeyEvent.KEYCODE_SLEEP : KeyEvent.KEYCODE_WAKEUP;
                    for (int action = 0; action <= 1; action++)
                        platform.inject(new KeyEvent(now, now, action, key, 0), false);
                } else if (args[0].equals("ROTATE")) {
                    platform.rotate(args[1].equals("LEFT") ? 1 : -1);
                } else {
                    platform.volume(args[1].equals("UP") ? 1 : -1);
                }
                if (!args[0].equals("VOLUME")) checkDisplaySoon();
            } catch (Exception e) {
                System.out.println("RULIDOT_PANEL_ERROR " + args[0] + " " + e);
            }
            return;
        }
        // Synchronous key injection can block for the entire input timeout
        // while asleep, including any wake command queued behind it.
        if ((args[0].equals("KEY") || args[0].equals("TEXT")) &&
                !line.equals("KEY " + KeyEvent.KEYCODE_WAKEUP) && !platform.isInteractive())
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
            if (panel && code == KeyEvent.KEYCODE_WAKEUP) checkDisplaySoon();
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
            if (action < 0 || action > MotionEvent.ACTION_CANCEL) throw new IllegalArgumentException("Invalid touch");
            // An input already in the pipe may belong to the previous orientation.
            boolean wide = landscape;
            if (x < 0 || x >= (wide ? HEIGHT : WIDTH) || y < 0 || y >= (wide ? WIDTH : HEIGHT)) return;
            if (action == MotionEvent.ACTION_DOWN) down = now;
            // DocumentsUI distinguishes fingers from the unknown tool used
            // by the short obtain() overload, even with a touchscreen source.
            touch[0].x = x;
            touch[0].y = y;
            touch[0].pressure = action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL ? 0 : 1;
            MotionEvent event = MotionEvent.obtain(down, now, action, 1, finger, touch,
                    0, 0, 1, 1, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            try { if (!send(event)) return; } finally { event.recycle(); }
        }
        if (!line.startsWith("2 ")) System.out.println("Android input " + line);
    }

    @Override
    public void run() {
        if (reader == null) {
            if (panel) refreshDisplay();
            changeMirror();
            return;
        }
        if (held != null) {
            held.close();
            held = null;
        }
        ready = true;
        if (requestedLandscape != landscape) changeMirror();
        onImageAvailable(reader);
    }

    // A headless app_process may receive no display-listener callbacks.
    // Check after asynchronous transitions, and occasionally for changes
    // made outside the panel (e.g. timeout or an app requesting landscape).
    private void checkDisplaySoon() {
        handler.sendEmptyMessageDelayed(1, 100);
        handler.sendEmptyMessageDelayed(1, 450);
    }

    @Override public boolean handleMessage(Message message) {
        refreshDisplay();
        if (message.what == 0) handler.sendEmptyMessageDelayed(0, 1000);
        return true;
    }

    private void refreshDisplay() {
        try {
            boolean interactive = platform.isInteractive();
            if (awake == null || awake != interactive) {
                awake = interactive;
                System.out.println(interactive ? "RULIDOT_PANEL ON" : "RULIDOT_PANEL OFF");
            }
            requestedLandscape = (platform.rotation() & 1) != 0;
            if (reader != null && ready && requestedLandscape != landscape) changeMirror();
        } catch (Exception e) {
            System.out.println("RULIDOT_PANEL_ERROR DISPLAY " + e);
        }
    }

    // Only change readers between credits. The host must have copied all
    // planes before we can release the previous reader and its held image.
    private void changeMirror() {
        try {
            if (reader != null) {
                reader.setOnImageAvailableListener(null, null);
                platform.destroy(display);
                reader.close();
            }
            landscape = requestedLandscape;
            int w = landscape ? HEIGHT : WIDTH, h = landscape ? WIDTH : HEIGHT;
            // The optional layer extractor understands portrait planes only.
            reader = platform.createReader(w, h, !landscape && frame.capacity() > BYTES);
            // SurfaceFlinger can publish the only frame of a static page
            // before mirror() returns. Subscribe before exposing the surface.
            reader.setOnImageAvailableListener(this, handler);
            display = platform.mirror(reader.getSurface(), w, h);
        } catch (Exception e) {
            throw new IllegalStateException("Cannot configure Android display", e);
        }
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
        handler = new Handler(thread.getLooper(), this);
        boolean layers = frame.capacity() > BYTES;
        if (layers) {
            for (int i = TABLE; i < frame.capacity(); i += 8) frame.putLong(i, 0);
        }
        System.out.println("Rulidot keyboard " + (keyboardUid == 0 ? "keys" : "ime"));
        panel = platform.preparePanel();
        handler.post(this);
        if (panel) handler.sendEmptyMessageDelayed(0, 1000);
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
            thread.quitSafely();
            thread.join();
            if (reader != null) platform.destroy(display);
            if (held != null) held.close();
            if (reader != null) reader.close();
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

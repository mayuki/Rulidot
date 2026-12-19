import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.media.Image;
import android.media.ImageReader;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyEvent;
import android.view.MotionEvent;
import android.view.Surface;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.RandomAccessFile;
import java.lang.reflect.Method;
import java.nio.ByteBuffer;
import java.nio.channels.FileChannel;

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
    private long down;
    private ByteBuffer frame;
    private boolean ready = true;

    private LiveDisplay() throws Exception {}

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
        try (Image image = reader.acquireLatestImage()) {
            if (image == null) return;
            Image.Plane plane = image.getPlanes()[0];
            int stride = plane.getRowStride();
            if (plane.getPixelStride() != 4 || stride < ROW)
                throw new IllegalStateException("Unexpected pixel layout");
            ByteBuffer src = plane.getBuffer();
            frame.clear();
            if (stride == ROW) {
                src.limit(ROW * HEIGHT);
                frame.put(src);
            } else {
                for (int y = 0; y < HEIGHT; y++) {
                    src.limit(y * stride + ROW);
                    src.position(y * stride);
                    frame.put(src);
                }
            }
            ready = false;
            System.out.println("RULIDOT_FRAME");
        }
    }

    private void send(InputEvent event) throws Exception {
        if (!Boolean.TRUE.equals(inject.invoke(manager, event, 0)))
            throw new IllegalStateException("Input rejected");
    }

    private void input(String line) throws Exception {
        String[] args = line.split(" ");
        long now = SystemClock.uptimeMillis();
        if (args[0].equals("KEY")) {
            int code = Integer.parseInt(args[1]);
            for (int action : new int[] { KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP }) {
                send(new KeyEvent(now, now, action, code, 0, 0, -1, 0, 0, InputDevice.SOURCE_KEYBOARD));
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
            try { send(event); } finally { event.recycle(); }
        }
        if (!line.startsWith("2 ")) System.out.println("Android input " + line);
    }

    @Override
    public void run() {
        ready = true;
        onImageAvailable(reader);
    }

    private void start() throws Exception {
        try (RandomAccessFile file = new RandomAccessFile("/dev/shm/android.rgba", "rw")) {
            if (file.length() != ROW * HEIGHT) throw new IllegalStateException("Wrong shared buffer size");
            frame = file.getChannel().map(FileChannel.MapMode.READ_WRITE, 0, ROW * HEIGHT);
        }
        HandlerThread thread = new HandlerThread("frames");
        thread.start();
        Handler handler = new Handler(thread.getLooper());
        reader = ImageReader.newInstance(WIDTH, HEIGHT, PixelFormat.RGBA_8888, 3);
        reader.setOnImageAvailableListener(this, handler);
        IBinder display = mirror(reader.getSurface());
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
            reader.close();
        }
    }

    public static void main(String[] args) {
        try {
            new LiveDisplay().start();
        } catch (Throwable e) {
            e.printStackTrace();
            System.exit(1);
        }
    }
}

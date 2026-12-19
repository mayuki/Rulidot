import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Typeface;
import android.os.Build;
import android.view.Surface;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;

// Runs in a standalone app_process on the ARM64 API 34 guest. Use the
// image's private layer API without linking the API 23 demo against it.
public final class SurfaceDemo {
    private static final int WIDTH = 720, HEIGHT = 1280, HORIZON = 560;
    private static final int PAPER = 0xfff4fbf8, INK = 0xff123d40;
    private final Object control;
    private final Object queue;
    private final Surface surface;

    private SurfaceDemo(String name, int height, int z) throws Exception {
        Class<?> builder = Class.forName("android.view.SurfaceControl$Builder");
        Class<?> sc = Class.forName("android.view.SurfaceControl");
        Object b = builder.getConstructor().newInstance();
        builder.getMethod("setName", String.class).invoke(b, name);
        builder.getMethod("setBLASTLayer").invoke(b);
        control = builder.getMethod("build").invoke(b);

        Class<?> blast = Class.forName("android.graphics.BLASTBufferQueue");
        queue = blast.getConstructor(String.class, sc, int.class, int.class, int.class)
                .newInstance(name, control, WIDTH, height, android.graphics.PixelFormat.RGBA_8888);
        surface = (Surface) blast.getMethod("createSurface").invoke(queue);
        Class<?> tx = Class.forName("android.view.SurfaceControl$Transaction");
        Object t = tx.getConstructor().newInstance();
        tx.getMethod("setLayer", sc, int.class).invoke(t, control, z);
        tx.getMethod("show", sc).invoke(t, control);
        tx.getMethod("apply").invoke(t);
        tx.getMethod("close").invoke(t);
    }

    private void release() throws Exception {
        surface.release();
        queue.getClass().getMethod("destroy").invoke(queue);
        control.getClass().getMethod("release").invoke(control);
    }

    private void sky() throws Exception {
        Canvas c = surface.lockCanvas(null);
        c.translate(-110, 0);
        c.scale(2, 2);
        AndroidDemo.landscape(c, false);
        surface.unlockCanvasAndPost(c);
    }

    private void info(String services, String packages, boolean offline, boolean apps) throws Exception {
        Canvas c = surface.lockCanvas(null);
        c.drawColor(PAPER);
        c.translate(0, HORIZON);
        Paint p = new Paint(Paint.ANTI_ALIAS_FLAG);
        p.setTypeface(Typeface.DEFAULT_BOLD);
        p.setColor(0xff007569);
        p.setTextSize(23);
        c.drawText("RULIDOT    /    AOSP", 54, 86, p);
        if (offline) {
            p.setColor(0xff527571);
            String state = apps ? "APK TEST    /    OFFLINE" : "OFFLINE";
            c.drawText(state, 666 - p.measureText(state), 86, p);
        }
        p.setTextSize(78);
        p.setColor(INK);
        c.drawText("Android " + Build.VERSION.RELEASE, 50, 188, p);
        p.setTextSize(28);
        p.setTypeface(Typeface.DEFAULT);
        c.drawText("API " + Build.VERSION.SDK_INT + "     •     " + Build.SUPPORTED_ABIS[0]
                + "     •     ART " + System.getProperty("java.vm.version"), 54, 250, p);
        String[] labels = {"Binder services", "Packages", "SurfaceFlinger"};
        String[] values = {services, packages, WIDTH + " × " + HEIGHT};
        p.setTextSize(32);
        for (int i = 0; i < labels.length; i++) {
            int y = 316 + i * 116;
            p.setColor(0xffc3ded8);
            c.drawRect(54, y, 666, y + 2, p);
            p.setColor(INK);
            p.setTypeface(Typeface.DEFAULT);
            c.drawText(labels[i], 54, y + 69, p);
            p.setTypeface(Typeface.DEFAULT_BOLD);
            c.drawText(values[i], 666 - p.measureText(values[i]), y + 69, p);
        }
        if (apps) {
            p.setTextSize(24);
            p.setTypeface(Typeface.DEFAULT);
            p.setColor(0xff007569);
            c.drawText("Phase 600    /    SystemUI + PermissionController", 54, 693, p);
        }
        surface.unlockCanvasAndPost(c);
    }

    // ActivityManager and the layer list identify the window. Reject a
    // blank or still-black frame while waiting for its first composition.
    private static boolean hasContent(Bitmap image) {
        int dark = 0, light = 0;
        int[] row = new int[WIDTH];
        for (int y = 80; y < HEIGHT - 80; y += 8) {
            image.getPixels(row, 0, WIDTH, 0, y, WIDTH, 1);
            for (int x = 0; x < WIDTH; x += 4) {
                int c = row[x];
                int sum = ((c >> 16) & 255) + ((c >> 8) & 255) + (c & 255);
                if (sum < 300) dark++;
                if (sum > 600) light++;
            }
        }
        System.out.println("Frame samples: dark=" + dark + " light=" + light);
        return dark > 100 && light > 100;
    }

    private static void verifyCapture() throws Exception {
        // screencap reads the composed display through Binder. Neither source
        // buffer contains both test pixels. Allow time for the first vsync.
        String file = "/data/composed.png";
        for (int attempt = 0; attempt < 8; attempt++) {
            Thread.sleep(300);
            // A filename would make screencap send a media scan broadcast
            // before ActivityManager has completed its boot sequence.
            Process child = new ProcessBuilder("/system/bin/screencap", "-p").start();
            try (InputStream input = child.getInputStream();
                 FileOutputStream output = new FileOutputStream(file)) {
                byte[] block = new byte[16384];
                int size;
                while ((size = input.read(block)) != -1) output.write(block, 0, size);
            }
            if (child.waitFor() != 0) throw new IllegalStateException("screencap failed");
            Bitmap image = BitmapFactory.decodeFile(file);
            if (image == null) throw new IllegalStateException("Invalid PNG");
            boolean ok = image.getWidth() == WIDTH && image.getHeight() == HEIGHT
                    && image.getPixel(582, 222) == 0xfffff5ce && image.getPixel(20, 800) == PAPER;
            image.recycle();
            if (ok) return;
        }
        throw new IllegalStateException("Composed display did not contain both layers");
    }

    public static void main(String[] args) throws Exception {
        if (args.length == 1 && args[0].equals("--settings")) {
            Bitmap frame = BitmapFactory.decodeFile("/data/settings.png");
            if (frame == null || frame.getWidth() != WIDTH || frame.getHeight() != HEIGHT ||
                    !hasContent(frame)) throw new IllegalStateException("Invalid Settings capture");
            frame.recycle();
            System.out.println("Settings screen OK: 720x1280, nonblank SurfaceFlinger capture");
            return;
        }
        System.out.println("SurfaceDemo: preparing Canvas layers");
        Typeface.class.getMethod("loadPreinstalledSystemFontMap").invoke(null);
        // BLAST controls the buffer origin. Put the short landscape over a
        // display-sized background so the two surfaces can share an origin.
        SurfaceDemo landscape = new SurfaceDemo("Rulidot Landscape", HORIZON, 1001);
        SurfaceDemo status = new SurfaceDemo("Rulidot Status", HEIGHT, 1000);
        landscape.sky();
        status.info(args[0], args[1], args.length > 2 && args[2].equals("1"),
                args.length > 3 && args[3].equals("1"));
        System.out.println("SurfaceDemo: posted both buffers");
        verifyCapture();
        status.release();
        landscape.release();
        if (!new File("/data/composed.png").renameTo(new File("/data/verified.png")))
            throw new IllegalStateException("Failed to save screenshot");
        System.out.println("SurfaceFlinger OK: 720x1280, both layers verified");
    }
}

import android.graphics.PixelFormat;
import android.graphics.Rect;
import android.graphics.Typeface;
import android.media.AudioManager;
import android.media.Image;
import android.media.ImageReader;
import android.os.Build;
import android.os.IBinder;
import android.view.InputEvent;
import android.view.Surface;
import java.lang.reflect.Method;

// Android framework calls for the live mirror, compiled against the
// public API 23 android.jar. Resolve layer-only APIs only in GPU mode.
final class DisplayPlatform {
    private final Class<?> sc = Class.forName("android.view.SurfaceControl");
    private final Class<?> inputManager = Class.forName("android.hardware.input.InputManagerGlobal");
    private final Object manager = inputManager.getMethod("getInstance").invoke(null);
    private final Method inject = inputManager.getMethod("injectInputEvent", InputEvent.class, int.class);
    private final Method interactive = Class.forName("android.os.IPowerManager").getMethod("isInteractive");
    private final Object power = service("power", "android.os.IPowerManager");
    private Object window;
    private Class<?> wm;
    private Method getRotation;
    private Method hardwareBuffer, bufferId;

    DisplayPlatform() throws Exception { }

    private static Object service(String name, String type) throws Exception {
        IBinder binder = (IBinder) Class.forName("android.os.ServiceManager")
                .getMethod("getService", String.class).invoke(null, name);
        return Class.forName(type + "$Stub").getMethod("asInterface", IBinder.class)
                .invoke(null, binder);
    }

    boolean preparePanel() throws Exception {
        if (Build.VERSION.SDK_INT < 37) return false;
        wm = Class.forName("android.view.IWindowManager");
        window = service("window", wm.getName());
        getRotation = wm.getMethod("getDefaultDisplayRotation");
        return true;
    }

    int rotation() throws Exception {
        return (int) getRotation.invoke(window);
    }

    void rotate(int delta) throws Exception {
        int target = (rotation() + delta + 4) % 4;
        wm.getMethod("freezeDisplayRotation", int.class, int.class, String.class)
                .invoke(window, 0, target, "Rulidroid");
        // Launcher3 requests portrait on phones. Follow the panel while
        // rotated and return to the normal app policy in natural orientation.
        wm.getMethod("setFixedToUserRotation", int.class, int.class).invoke(window, 0, target == 0 ? 0 : 2);
    }

    void volume(int direction) throws Exception {
        Class<?> type = Class.forName("android.media.IAudioService");
        Object audio = service("audio", type.getName());
        int music = AudioManager.STREAM_MUSIC;
        type.getMethod("adjustStreamVolume", int.class, int.class, int.class, String.class)
                .invoke(audio, music, direction, AudioManager.FLAG_SHOW_UI, "android");
        int value = (int) type.getMethod("getStreamVolume", int.class).invoke(audio, music);
        int max = (int) type.getMethod("getStreamMaxVolume", int.class).invoke(audio, music);
        System.out.println("RULIDOT_VOLUME " + value + " " + max);
    }

    static void loadFonts() throws Exception {
        // Standalone app_process lacks Zygote's font map. The older
        // Canvas demo in the same DEX has no such framework method.
        if (Build.VERSION.SDK_INT >= 34)
            Typeface.class.getMethod("loadPreinstalledSystemFontMap").invoke(null);
    }

    boolean isInteractive() throws Exception {
        return Boolean.TRUE.equals(interactive.invoke(power));
    }

    boolean inject(InputEvent event, boolean wait) throws Exception {
        return Boolean.TRUE.equals(inject.invoke(manager, event, wait ? 2 : 0));
    }

    ImageReader createReader(int width, int height, boolean layers) throws Exception {
        if (!layers) return ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 3);
        hardwareBuffer = Image.class.getMethod("getHardwareBuffer");
        bufferId = Class.forName("android.hardware.HardwareBuffer").getMethod("getId");
        // Vendor usage bit 0 identifies only this non-secure mirror.
        return (ImageReader) ImageReader.class.getMethod("newInstance",
                int.class, int.class, int.class, int.class, long.class)
                .invoke(null, width, height, PixelFormat.RGBA_8888, 3, 0x10000003L);
    }

    long bufferId(Image image) {
        try (AutoCloseable buffer = (AutoCloseable) hardwareBuffer.invoke(image)) {
            return (long) bufferId.invoke(buffer);
        } catch (Exception e) {
            throw new IllegalStateException("Cannot identify Android display buffer", e);
        }
    }

    private android.hardware.display.VirtualDisplay virtualDisplay;

    IBinder mirror(Surface surface, int width, int height) throws Exception {
        if (Build.VERSION.SDK_INT >= 37) {
            // Android 17 moved the mirror operation out of SurfaceControl.
            virtualDisplay = (android.hardware.display.VirtualDisplay)
                android.hardware.display.DisplayManager.class.getMethod("createVirtualDisplay",
                    String.class, int.class, int.class, int.class, Surface.class)
                    .invoke(null, "Rulidroid", width, height, 0, surface);
            if (virtualDisplay == null) throw new IllegalStateException("Could not mirror display 0");
            return null;
        }
        IBinder display = (IBinder) sc.getMethod("createDisplay", String.class, boolean.class)
                .invoke(null, "Rulidot", false);
        Rect bounds = new Rect(0, 0, width, height);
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

    void destroy(IBinder display) throws Exception {
        if (virtualDisplay != null) {
            virtualDisplay.release();
            virtualDisplay = null;
            return;
        }
        sc.getMethod("destroyDisplay", IBinder.class).invoke(null, display);
    }
}

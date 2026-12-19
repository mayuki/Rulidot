import android.content.res.Resources;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.Rect;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.os.Build;

// A standalone DEX entry point. The framework draws every pixel inside the guest.
public final class AndroidDemo {
    private static native int registerFramework();

    public static void main(String[] args) throws Exception {
        // app_process has already registered the framework JNI methods.
        if (args.length == 0) {
            System.load("/data/bridge.so");
            int status = registerFramework();
            if (status != 0) throw new IllegalStateException("Framework JNI registration failed: " + status);
        }

        System.out.println("Android " + Build.VERSION.RELEASE + " API " + Build.VERSION.SDK_INT
                + " / " + Build.MODEL + " / ART " + System.getProperty("java.vm.version"));
        // A standalone app_process has no Zygote to supply the shared font map.
        if (Build.VERSION.SDK_INT == 34)
            Typeface.class.getMethod("loadPreinstalledSystemFontMap").invoke(null);
        AndroidDemo demo = new AndroidDemo();
        demo.draw();
        String socket = System.getenv("WAYLAND_DISPLAY");
        if (socket == null) throw new IllegalStateException("Run under wland");
        if (!socket.startsWith("/")) socket = System.getenv("XDG_RUNTIME_DIR") + "/" + socket;
        try (Wayland window = new Wayland(socket, demo.bitmap)) {
            while (window.nextClick()) {
                if (!demo.button.contains(window.x, window.y)) continue;
                demo.night = !demo.night;
                demo.draw();
                window.present();
            }
        }
    }

    private final Bitmap bitmap = Bitmap.createBitmap(480, 540, Bitmap.Config.ARGB_8888);
    private final Canvas canvas = new Canvas(bitmap);
    private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Rect button = new Rect(32, 449, 448, 509);
    private boolean night;

    private void text(String label, int x, int y, int size, int color, Typeface face) {
        paint.setColor(color);
        paint.setTextSize(size);
        paint.setTypeface(face);
        canvas.drawText(label, x, y, paint);
    }

    private static void ridge(Canvas canvas, Paint paint, int color, int... points) {
        Path path = new Path();
        path.moveTo(0, 280);
        for (int i = 0; i < points.length; i += 2) path.lineTo(points[i], points[i + 1]);
        path.lineTo(480, 280);
        path.close();
        paint.setColor(color);
        canvas.drawPath(path, paint);
    }

    static void landscape(Canvas canvas, boolean night) {
        Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        paint.setShader(new LinearGradient(0, 0, 0, 260, night ? 0xff0d173d : 0xff6cd4c8,
                night ? 0xff725fa6 : 0xffffe3ac, Shader.TileMode.CLAMP));
        canvas.drawRect(0, 0, 480, 280, paint);
        paint.setShader(null);
        paint.setColor(night ? 0xffe5edff : 0xfffff5ce);
        if (night) {
            for (int i = 0; i < 36; i++)
                canvas.drawCircle((i * 137) % 480, 12 + (i * 73) % 160, 1 + i % 2, paint);
        }
        canvas.drawCircle(346, 111, 54, paint);
        ridge(canvas, paint, night ? 0xff474983 : 0xff60b1a4, 0,170, 80,135, 182,190, 263,117, 380,202, 480,133);
        ridge(canvas, paint, night ? 0xff303364 : 0xff27867e, 0,214, 129,158, 200,200, 302,227, 438,162, 480,176);
        ridge(canvas, paint, night ? 0xff192849 : 0xff105453, 0,195, 135,235, 273,197, 366,238, 480,213);
    }

    private void draw() {
        int ink = night ? 0xffe4edff : 0xff123d40;
        int accent = night ? 0xff9dceff : 0xff007569;
        int paper = night ? 0xff101c33 : 0xfff4fbf8;
        canvas.drawColor(paper);
        landscape(canvas, night);

        text("RULIDOT    /    AOSP", 34, 323, 15, accent, Typeface.DEFAULT_BOLD);
        text("Android " + Build.VERSION.RELEASE, 32, 380, 46, ink, Typeface.DEFAULT_BOLD);
        text("API " + Build.VERSION.SDK_INT + "     •     " + Build.SUPPORTED_ABIS[0]
                + "     •     ART " + System.getProperty("java.vm.version"), 34, 416, 18, ink, Typeface.DEFAULT);
        paint.setColor(night ? 0xff28518a : 0xff007569);
        canvas.drawRoundRect(button.left, button.top, button.right, button.bottom, 30, 30, paint);
        Drawable icon = Resources.getSystem().getDrawable(android.R.drawable.ic_menu_compass, null);
        icon.setBounds(54, 463, 86, 495);
        icon.draw(canvas);
        text(night ? "Switch to day" : "Switch to night", 105, 486, 20, 0xffffffff, Typeface.DEFAULT_BOLD);
        System.out.println("Canvas: " + (night ? "night" : "day"));
    }
}

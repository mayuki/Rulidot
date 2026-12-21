package org.rulidot.counter;

import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;

// Test a reusable curved icon under different integer translations.
final class CanvasWorkload {
    final Path icon = new Path();
    final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
    int frames;
    CanvasWorkload() {
        icon.setFillType(Path.FillType.EVEN_ODD);
        icon.moveTo(0, 16);
        for (int i=0; i<16; ++i) {
            double a = Math.PI * i / 8;
            double b = a + Math.PI / 16;
            double z = a + Math.PI / 8;
            icon.cubicTo(16-16*(float)Math.cos(a),16-16*(float)Math.sin(a),
                         16-6*(float)Math.cos(b),16-6*(float)Math.sin(b),
                         16-16*(float)Math.cos(z),16-16*(float)Math.sin(z));
        }
        icon.close();
        icon.addCircle(16,16,6, Path.Direction.CCW);
    }
    void draw(Canvas c) {
        long start = System.nanoTime();
        for (int i = 0; i < 128; ++i) {
            c.save();
            c.translate((i%4)*35+(i%4<2?6:570), (i/4)*36+24);
            paint.setColor(i%2 == 0 ? 0xff41616b : 0xff7de8c3);
            c.drawPath(icon,paint);
            c.restore();
        }
        long dt = System.nanoTime()-start;
        android.util.Log.i("RulidroidBench","canvas-benchmark " + (++frames) + " " + dt);
    }
}

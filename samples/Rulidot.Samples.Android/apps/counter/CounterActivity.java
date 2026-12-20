package org.rulidot.counter;

import android.app.Activity;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Typeface;
import android.os.Build;
import android.os.Bundle;
import android.view.View;

// An ordinary APK. No host bridge, native libraries or permissions.
public final class CounterActivity extends Activity {
    private Counter counter;

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        counter = new Counter(this, state == null
                ? getSharedPreferences("counter", MODE_PRIVATE).getInt("count", 0)
                : state.getInt("count"));
        getWindow().setStatusBarColor(0xff10202a);
        setContentView(counter);
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        state.putInt("count", counter.count);
        super.onSaveInstanceState(state);
    }

    static final class Counter extends View implements View.OnClickListener, View.OnLongClickListener {
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final int ink = 0xff10202a, mint = 0xff7de8c3, white = 0xfff3f9f8;

        private int count;

        Counter(Activity owner, int value) {
            super(owner);
            count = value;
            setOnClickListener(this);
            setOnLongClickListener(this);
            setFocusable(true);
            update();
        }

        private void update() {
            setContentDescription("Count " + count + ". Tap to add one. Hold to reset.");
            invalidate();
        }

        private void setCount(int value) {
            count = value;
            getContext().getSharedPreferences("counter", MODE_PRIVATE).edit().putInt("count", count).apply();
            update();
        }

        @Override public void onClick(View v) { setCount(count + 1); }
        @Override public boolean onLongClick(View v) { setCount(0); return true; }

        private void label(Canvas c, String text, int y, int size, int color) {
            paint.setColor(color);
            paint.setTextSize(size);
            paint.setTextAlign(Paint.Align.CENTER);
            paint.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            c.drawText(text, 180, y, paint);
        }

        @Override protected void onDraw(Canvas c) {
            c.drawColor(ink);
            float scale = Math.min(getWidth() / 360f, getHeight() / 600f);
            c.translate((getWidth() - 360 * scale) / 2, (getHeight() - 600 * scale) / 2);
            c.scale(scale, scale);
            label(c, "RULIDOT   /   COUNTER", 58, 13, mint);
            label(c, "Android " + Build.VERSION.RELEASE + "   ·   API " + Build.VERSION.SDK_INT, 86, 16, white);
            int accent = count == 0 ? mint : 0xffffbc84;
            paint.setColor(0xff193540);
            c.drawCircle(180, 273, 109, paint);
            for (int i = 0; i < 24; i++) {
                paint.setColor(i < count % 24 ? accent : 0xff41616b);
                double angle = i * Math.PI / 12;
                c.drawCircle(180 + 126 * (float)Math.sin(angle),
                        273 - 126 * (float)Math.cos(angle), 4, paint);
            }
            label(c, String.valueOf(count), 291, count < 1000 ? 88 : 36, white);
            label(c, count == 1 ? "TAP" : "TAPS", 326, 13, accent);
            paint.setColor(accent);
            c.drawRoundRect(43, 457, 317, 521, 32, 32, paint);
            label(c, "+   Add one", 496, 20, ink);
            label(c, "Touch and hold to reset", 557, 14, 0xffb5c6ca);
        }
    }
}

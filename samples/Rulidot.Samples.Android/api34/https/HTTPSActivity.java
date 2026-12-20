package org.rulidot.https;

import android.app.Activity;
import android.graphics.drawable.GradientDrawable;
import android.os.Bundle;
import android.os.Process;
import android.util.Log;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.InetAddress;
import java.net.URL;
import javax.net.ssl.HttpsURLConnection;

// No host HTTP client, application-specific resolver or custom trust settings.
public final class HTTPSActivity extends Activity {
    private static final String TAG = "RulidotHttps";
    private static final String ENDPOINT = "https://example.com/";
    private static final int INK = 0xff10202a, MINT = 0xff7de8c3;
    private LinearLayout layout;
    private TextView status, details, button;
    private final GradientDrawable background = new GradientDrawable();
    private int requests;
    private boolean busy;

    private TextView label(String text, int size, int color) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextSize(size);
        view.setTextColor(color);
        view.setPadding(0, 12, 0, 12);
        layout.addView(view);
        return view;
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().setStatusBarColor(INK);
        layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setPadding(64, 96, 64, 72);
        layout.setBackgroundColor(INK);
        label("RULIDOT    /    ANDROID 14", 14, MINT);
        status = label("", 44, MINT);
        status.setPadding(0, 86, 0, 8);
        label(ENDPOINT, 22, 0xfff3f9f8);
        details = label("", 17, 0xffb5c6ca);
        details.setPadding(0, 44, 0, 0);
        details.setLayoutParams(new LinearLayout.LayoutParams(-1, 0, 1));
        button = label("Request again", 18, INK);
        button.setGravity(Gravity.CENTER);
        button.setPadding(0, 28, 0, 28);
        background.setCornerRadius(60);
        button.setBackground(background);
        button.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { request(); }
        });
        setContentView(layout);
        request();
    }

    private void request() {
        if (busy) return;
        busy = true;
        requests++;
        button.setEnabled(false);
        background.setColor(0xffb5c6ca);
        status.setText("Connecting…");
        details.setText("GET");
        new Thread("https") {
            @Override public void run() { download(); }
        }.start();
    }

    private void download() {
        try {
            URL url = new URL(ENDPOINT);
            Log.i(TAG, "Resolving " + url.getHost() + " UID=" + Process.myUid());
            InetAddress ip = InetAddress.getByName(url.getHost());
            Log.i(TAG, "DNS " + ip.getHostAddress());
            HttpsURLConnection c = (HttpsURLConnection) url.openConnection();
            try {
                c.setConnectTimeout(12000);
                c.setReadTimeout(12000);
                c.setUseCaches(false);
                c.setInstanceFollowRedirects(false);
                int code = c.getResponseCode();
                if (code != 200) throw new IOException("HTTP " + code);
                String cipher = c.getCipherSuite();
                String peer = c.getPeerPrincipal().getName();
                ByteArrayOutputStream data = new ByteArrayOutputStream();
                try (InputStream in = c.getInputStream()) {
                    byte[] buf = new byte[4096];
                    for (int n; (n = in.read(buf)) != -1;) {
                        if (data.size() + n > 65536) throw new IOException("Response too large");
                        data.write(buf, 0, n);
                    }
                }
                if (!data.toString("UTF-8").contains("Example Domain"))
                    throw new IOException("Unexpected response body");
                Log.i(TAG, "OK HTTP 200 bytes=" + data.size() + " cipher=" + cipher + " peer=" + peer
                        + " PID=" + Process.myPid() + " UID=" + Process.myUid());
                show(true, "Example Domain  ·  " + data.size() + " bytes\n\n" + ip.getHostAddress()
                        + "\n" + peer + "\n\n" + cipher + "\n\nRequest " + requests);
            } finally { c.disconnect(); }
        } catch (Exception ex) {
            Log.e(TAG, "Failed " + ex, ex);
            show(false, ex.toString());
        }
    }

    private void show(boolean ok, String message) {
        runOnUiThread(new Runnable() {
            @Override public void run() {
                int accent = ok ? MINT : 0xffffbc84;
                status.setTextColor(accent);
                status.setText(ok ? "HTTP 200" : "Failed");
                details.setText(message);
                background.setColor(accent);
                button.setEnabled(true);
                busy = false;
            }
        });
    }
}

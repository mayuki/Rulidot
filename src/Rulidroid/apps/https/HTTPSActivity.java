package org.rulidot.https;

import android.app.Activity;
import android.graphics.drawable.GradientDrawable;
import android.net.ConnectivityManager;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkInfo;
import android.net.NetworkRequest;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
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
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import javax.net.ssl.HttpsURLConnection;

// No host HTTP client, application-specific resolver or custom trust settings.
public final class HTTPSActivity extends Activity {
    private static final String TAG = "RulidotHttps";
    private static final String ENDPOINT = "https://example.com/";
    private static final int INK = 0xff10202a, MINT = 0xff7de8c3;
    private LinearLayout layout;
    private TextView status, details, button;
    private final GradientDrawable background = new GradientDrawable();
    private Request current;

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
        label("RULIDOT    /    ANDROID " + Build.VERSION.RELEASE, 14, MINT);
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
        current = (Request) getLastNonConfigurationInstance();
        if (current == null) {
            request();
        } else {
            current.screen = this;
            render();
        }
    }

    // Keep the current transfer and its result across Android's startup
    // configuration changes. Only the main thread touches the screen.
    @Override public Object onRetainNonConfigurationInstance() {
        return current;
    }

    @Override protected void onDestroy() {
        if (current != null && current.screen == this) current.screen = null;
        super.onDestroy();
    }

    private static final class Request {
        final int number;
        HTTPSActivity screen;
        String result;
        boolean ok;

        Request(int number) { this.number = number; }

        void start(ConnectivityManager cm) {
            new Thread("https") {
                @Override public void run() {
                    try {
                        finish(true, download(cm, number));
                    } catch (Exception ex) {
                        Log.e(TAG, "Failed " + ex, ex);
                        finish(false, ex.toString());
                    }
                }
            }.start();
        }

        void finish(boolean success, String message) {
            new Handler(Looper.getMainLooper()).post(new Runnable() {
                @Override public void run() {
                    result = message;
                    ok = success;
                    if (screen != null) screen.render();
                }
            });
        }
    }

    private void request() {
        if (current != null && current.result == null) return;
        current = new Request(current == null ? 1 : current.number + 1);
        current.screen = this;
        render();
        current.start((ConnectivityManager) getApplicationContext().getSystemService(CONNECTIVITY_SERVICE));
    }

    private void render() {
        boolean busy = current.result == null;
        int accent = busy ? 0xffb5c6ca : current.ok ? MINT : 0xffffbc84;
        status.setTextColor(accent);
        status.setText(busy ? "Connecting…" : current.ok ? "HTTP 200" : "Failed");
        details.setText(busy ? "Checking the default network…" : current.result);
        background.setColor(accent);
        button.setEnabled(!busy);
    }

    private static Network checkNetwork(ConnectivityManager cm, int number) throws Exception {
        Network active = cm.getActiveNetwork();
        if (active == null) throw new IOException("No default network");
        CountDownLatch available = new CountDownLatch(1);
        CountDownLatch validated = new CountDownLatch(1);
        ConnectivityManager.NetworkCallback callback = new ConnectivityManager.NetworkCallback() {
            @Override public void onAvailable(Network n) {
                if (active.equals(n)) available.countDown();
            }
            @Override public void onCapabilitiesChanged(Network n, NetworkCapabilities caps) {
                if (active.equals(n) && caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED))
                    validated.countDown();
            }
        };
        cm.registerNetworkCallback(new NetworkRequest.Builder()
                .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build(), callback);
        try {
            if (!available.await(5, TimeUnit.SECONDS)) throw new IOException("No network callback");
            // Android may still be checking Internet access when this Activity starts.
            // An unreachable probe endpoint need not block our own HTTPS request.
            validated.await(5, TimeUnit.SECONDS);
        } finally {
            cm.unregisterNetworkCallback(callback);
        }
        NetworkInfo info = cm.getActiveNetworkInfo();
        NetworkCapabilities caps = cm.getNetworkCapabilities(active);
        LinkProperties link = cm.getLinkProperties(active);
        if (!active.equals(cm.getActiveNetwork()) || info == null || !info.isConnected()
                || caps == null || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                || !caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
                || link == null || !"eth0".equals(link.getInterfaceName()) || link.getDnsServers().isEmpty())
            throw new IOException("Expected connected Ethernet with DNS");
        Log.i(TAG, "ConnectivityManager active=" + active + " connected=" + info.isConnected()
                + " transport=ETHERNET interface=" + link.getInterfaceName() + " internet=true"
                + " validated=" + caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
                + " callback=available request=" + number + " PID=" + Process.myPid()
                + " UID=" + Process.myUid());
        return active;
    }

    private static String download(ConnectivityManager cm, int number) throws Exception {
        Network active = checkNetwork(cm, number);
        URL url = new URL(ENDPOINT);
        Log.i(TAG, "Resolving " + url.getHost() + " UID=" + Process.myUid());
        InetAddress ip = active.getByName(url.getHost());
        Log.i(TAG, "DNS " + ip.getHostAddress());
        HttpsURLConnection c = (HttpsURLConnection) (number == 1
                ? url.openConnection() : active.openConnection(url));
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
            NetworkCapabilities caps = cm.getNetworkCapabilities(active);
            if (!active.equals(cm.getActiveNetwork()) || caps == null)
                throw new IOException("Default network changed");
            boolean validated = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED);
            Log.i(TAG, "OK HTTP 200 bytes=" + data.size() + " cipher=" + cipher + " peer=" + peer
                    + " network=" + active + " request=" + number
                    + " PID=" + Process.myPid() + " UID=" + Process.myUid());
            return "Ethernet  ·  Connected  ·  " + (validated ? "Validated" : "Unvalidated")
                    + "\neth0  ·  Network " + active + "\n\nExample Domain  ·  " + data.size() + " bytes\n"
                    + ip.getHostAddress()
                    + "\n" + peer + "\n\n" + cipher + "\n\nRequest " + number;
        } finally { c.disconnect(); }
    }
}

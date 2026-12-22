package org.rulidot.devnet;

import android.app.Activity;
import android.app.Instrumentation;
import android.net.ConnectivityManager;
import android.net.Network;
import android.os.Bundle;
import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStreamReader;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.URL;
import java.nio.charset.StandardCharsets;

// Only installed on the disposable ADB test disk. The desktop test owns
// both endpoints and sends a different challenge on each run.
public final class NetworkTest extends Instrumentation {
    private Bundle options;

    @Override public void onCreate(Bundle args) {
        options = args;
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        try {
            String nonce = options.getString("nonce");
            http("127.0.0.1", Integer.parseInt(options.getString("reverse")), nonce);
            String direct = options.getString("direct");
            if (direct != null) {
                int port = Integer.parseInt(direct);
                ConnectivityManager cm = getTargetContext().getSystemService(ConnectivityManager.class);
                // On installation the app UID can briefly be BLOCKED even
                // after ConnectivityService has selected Ethernet.
                Network active = cm.getActiveNetwork();
                for (int i = 0; i < 50 && active == null; i++) {
                    Thread.sleep(100);
                    active = cm.getActiveNetwork();
                }
                if (active == null) throw new IOException("No default network " + cm.getActiveNetworkInfo());
                result.putString("network", active.toString());
                if ("yes".equals(options.getString("allow"))) {
                    http("10.0.2.2", port, nonce);
                    result.putString("http", "ok");
                    datagram(port, nonce);
                    result.putString("udp", "ok");
                } else {
                    checkBlocked(port);
                }
            }
            finish(Activity.RESULT_OK, result);
        } catch (Exception e) {
            result.putString("error", android.util.Log.getStackTraceString(e));
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void checkBlocked(int port) throws IOException {
        try (Socket socket = new Socket()) {
            try {
                socket.connect(new InetSocketAddress("10.0.2.2", port), 3000);
            } catch (java.net.ConnectException expected) {
                return;
            }
            throw new IOException("Unexpected host access");
        }
    }

    private void http(String host, int port, String nonce) throws IOException {
        HttpURLConnection connection = (HttpURLConnection)new URL("http://" + host + ":" + port + "/" + nonce).openConnection();
        connection.setConnectTimeout(5000);
        connection.setReadTimeout(5000);
        connection.setInstanceFollowRedirects(false);
        try (BufferedReader input = new BufferedReader(new InputStreamReader(connection.getInputStream(), StandardCharsets.US_ASCII))) {
            if (connection.getResponseCode() != 200 || !("http-" + nonce).equals(input.readLine()))
                throw new IOException("Bad HTTP response from " + host);
        } finally {
            connection.disconnect();
        }
    }

    private void datagram(int port, String nonce) throws IOException {
        try (DatagramSocket socket = new DatagramSocket()) {
            socket.setSoTimeout(5000);
            socket.connect(InetAddress.getByName("10.0.2.2"), port);
            byte[] data = nonce.getBytes(StandardCharsets.US_ASCII);
            socket.send(new DatagramPacket(data, data.length));
            DatagramPacket reply = new DatagramPacket(new byte[128], 128);
            socket.receive(reply);
            if (!("udp-" + nonce).equals(new String(reply.getData(), 0, reply.getLength(), StandardCharsets.US_ASCII)))
                throw new IOException("Bad UDP response");
        }
    }
}

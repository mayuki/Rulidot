package org.rulidot.keyboard;

import android.inputmethodservice.InputMethodService;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Handler;
import android.text.InputType;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.util.concurrent.Callable;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;

// Only the host composes text. This IME has no window, storage or Internet permission.
public final class HostKeyboard extends InputMethodService {
    private LocalServerSocket server;

    @Override public boolean onEvaluateInputViewShown() { return false; }
    @Override public boolean onEvaluateFullscreenMode() { return false; }

    @Override public void onCreate() {
        super.onCreate();
        Handler main = new Handler(getMainLooper());
        try {
            server = new LocalServerSocket("rulidot.keyboard");
        } catch (IOException e) {
            throw new IllegalStateException("Cannot start keyboard", e);
        }
        new Thread("host-keyboard") {
            @Override public void run() { listen(main); }
        }.start();
    }

    @Override public void onDestroy() {
        try { server.close(); } catch (IOException ignored) {}
        super.onDestroy();
    }

    private void listen(Handler main) {
        for (;;) {
            LocalSocket peer;
            try { peer = server.accept(); } catch (IOException closed) { return; }
            try (LocalSocket socket = peer) {
                // LiveDisplay runs as root. Do not accept commands from other apps.
                if (socket.getPeerCredentials().getUid() != 0) continue;
                socket.setSoTimeout(1500);
                DataInputStream in = new DataInputStream(socket.getInputStream());
                String command = in.readUTF();
                String text = in.readUTF();
                FutureTask<String> task = new FutureTask<>(new Callable<String>() {
                    @Override public String call() { return edit(command, text); }
                });
                main.post(task);
                try {
                    String result = task.get(1, TimeUnit.SECONDS);
                    new DataOutputStream(socket.getOutputStream()).writeUTF(result);
                } finally {
                    task.cancel(false);
                }
            } catch (Exception ignored) {
                // Do not retain or log editor contents when a session is closed.
            }
        }
    }

    private String edit(String command, String text) {
        InputConnection editor = getCurrentInputConnection();
        EditorInfo info = getCurrentInputEditorInfo();
        if (!getCurrentInputStarted() || editor == null || info == null ||
                info.inputType == InputType.TYPE_NULL) return "";
        if (command.equals("TEXT")) {
            // The omnibox treats a multi-character commit with a trailing space
            // as an autocomplete suggestion and strips its delimiter.
            if ("org.chromium.chrome".equals(info.packageName) && text.length() > 1 && text.endsWith(" ")) {
                if (!editor.commitText(text.substring(0, text.length() - 1), 1)) return "";
                editor.commitText(" ", 1);
            } else if (!editor.commitText(text, 1)) return "";
            // commitText is asynchronous. Make a synchronous, text-free query
            // before allowing a hardware key to overtake the queued edit.
            editor.getCursorCapsMode(0);
            return "OK";
        }
        if (command.equals("SELECT_ALL"))
            return editor.performContextMenuAction(android.R.id.selectAll) ? "OK" : "";
        if (command.equals("ENTER")) {
            int action = info.imeOptions & EditorInfo.IME_MASK_ACTION;
            if (action > EditorInfo.IME_ACTION_NONE &&
                    (info.imeOptions & EditorInfo.IME_FLAG_NO_ENTER_ACTION) == 0)
                return editor.performEditorAction(action) ? "OK" : "";
            return "";
        }
        if (!command.equals("COPY") && !command.equals("CUT")) return "";

        // Only return the explicit selection, never text surrounding the cursor.
        int variation = info.inputType & InputType.TYPE_MASK_VARIATION;
        int kind = info.inputType & InputType.TYPE_MASK_CLASS;
        if ((kind == InputType.TYPE_CLASS_TEXT && (
            variation == InputType.TYPE_TEXT_VARIATION_PASSWORD ||
            variation == InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD ||
            variation == InputType.TYPE_TEXT_VARIATION_WEB_PASSWORD)) ||
            (kind == InputType.TYPE_CLASS_NUMBER && variation == InputType.TYPE_NUMBER_VARIATION_PASSWORD)) return "";
        CharSequence selected = editor.getSelectedText(0);
        if (selected == null || selected.length() == 0 || selected.length() > 16384) return "";
        if (command.equals("CUT") && !editor.commitText("", 1)) return "";
        return selected.toString();
    }
}

package org.rulidot.storage;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import android.os.Bundle;
import android.os.Environment;
import android.provider.MediaStore;
import java.io.DataInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;

// Run with the app UID and no storage permissions. The second run must read
// the original files, even if Android was restarted between invocations.
public final class StorageTest extends Instrumentation {
    private static final byte[] DATA = "Rulidroid storage".getBytes(StandardCharsets.UTF_8);
    private boolean readOnly;

    @Override public void onCreate(Bundle args) {
        readOnly = "read".equals(args.getString("mode"));
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        try {
            probe(getTargetContext());
            finish(Activity.RESULT_OK, result);
        } catch (Exception e) {
            result.putString("error", e.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private void probe(Context context) throws IOException {
        String state = Environment.getExternalStorageState();
        if (!Environment.MEDIA_MOUNTED.equals(state)) throw new IOException("External storage " + state);
        File files = context.getExternalFilesDir(null);
        File cache = context.getExternalCacheDir();
        if (files == null || cache == null) throw new IOException("Missing app storage");
        File file = new File(files, "test.txt");
        if (!readOnly) {
            try (OutputStream out = new FileOutputStream(file)) { out.write(DATA); }
            File temp = File.createTempFile("probe", ".tmp", cache);
            if (!temp.delete()) throw new IOException("Cannot delete " + temp);
        }
        check(new FileInputStream(file));

        ContentResolver resolver = context.getContentResolver();
        SharedPreferences prefs = context.getSharedPreferences("storage", Context.MODE_PRIVATE);
        Uri uri;
        if (readOnly) {
            uri = Uri.parse(prefs.getString("download", ""));
        } else {
            // The build uses the API 23 jar, which predates MediaStore.Downloads.
            ContentValues values = new ContentValues();
            values.put(MediaStore.MediaColumns.DISPLAY_NAME, "Rulidroid.txt");
            values.put(MediaStore.MediaColumns.MIME_TYPE, "text/plain");
            values.put("is_pending", 1);
            uri = resolver.insert(Uri.parse("content://media/external_primary/downloads"), values);
            if (uri == null) throw new IOException("Cannot create download");
            try (OutputStream out = resolver.openOutputStream(uri)) { out.write(DATA); }
            values.clear();
            values.put("is_pending", 0);
            if (resolver.update(uri, values, null, null) != 1 ||
                    !prefs.edit().putString("download", uri.toString()).commit())
                throw new IOException("Cannot publish " + uri);
        }
        check(resolver.openInputStream(uri));
    }

    private static void check(InputStream stream) throws IOException {
        try (DataInputStream in = new DataInputStream(stream)) {
            byte[] bytes = new byte[DATA.length];
            in.readFully(bytes);
            if (!Arrays.equals(DATA, bytes) || in.read() != -1) throw new IOException("Data mismatch");
        }
    }
}

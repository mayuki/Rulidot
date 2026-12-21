package org.rulidot.ipc;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.ComponentName;
import android.content.ContentProviderClient;
import android.content.ContentResolver;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.net.Uri;
import android.os.Binder;
import android.os.Bundle;
import android.os.IBinder;
import android.os.Parcel;
import android.util.Log;
import java.util.Arrays;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

// Measure synchronous IPC separately from the framework work performed on a provider miss.
public final class IpcTest extends Instrumentation {
    private boolean batch;

    @Override public void onCreate(Bundle args) {
        batch = args != null && "true".equals(args.getString("batch"));
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        Context context = getTargetContext();
        ArrayBlockingQueue<IBinder> ready = new ArrayBlockingQueue<>(1);
        ServiceConnection connection = new ServiceConnection() {
            public void onServiceConnected(ComponentName name, IBinder remote) { ready.offer(remote); }
            public void onServiceDisconnected(ComponentName name) {}
        };
        try {
            if (!context.bindService(new Intent(context, Echo.class), connection, Context.BIND_AUTO_CREATE))
                throw new AssertionError("bindService");
            try {
                IBinder remote = ready.poll(30, TimeUnit.SECONDS);
                if (remote == null || remote instanceof Binder) throw new AssertionError("Expected remote Binder");
                measure(result, "echo", 500, new Operation() {
                    public void run(int i) throws Exception {
                        Parcel data = Parcel.obtain(), reply = Parcel.obtain();
                        try {
                            data.writeInt(i);
                            if (!remote.transact(IBinder.FIRST_CALL_TRANSACTION, data, reply, 0)
                                    || reply.readInt() != i + 1) throw new AssertionError("echo");
                        } finally {
                            reply.recycle();
                            data.recycle();
                        }
                    }
                });
                ContentResolver resolver = context.getContentResolver();
                Uri uri = Uri.parse("content://org.rulidot.ipc.absent");
                measure(result, "missing", 200, new Operation() {
                    public void run(int i) {
                        ContentProviderClient provider = resolver.acquireContentProviderClient(uri);
                        if (provider != null) {
                            provider.release();
                            throw new AssertionError("Unexpected provider");
                        }
                    }
                });
            } finally {
                context.unbindService(connection);
            }
            finish(Activity.RESULT_OK, result);
        } catch (Throwable error) {
            result.putString("error", Log.getStackTraceString(error));
            finish(Activity.RESULT_CANCELED, result);
        }
    }

    private interface Operation { void run(int iteration) throws Exception; }

    private void measure(Bundle result, String name, int count, Operation operation) throws Exception {
        for (int i = 0; i < 30; i++) operation.run(i);
        if (batch) {
            // Only read the clock at batch boundaries so faster clock reads cannot
            // account for a per-transaction improvement.
            long[] averages = new long[11];
            for (int b = 0; b < averages.length; b++) {
                long start = System.nanoTime();
                for (int i = 0; i < count; i++) operation.run(i);
                averages[b] = (System.nanoTime() - start) / count;
            }
            Arrays.sort(averages);
            result.putString(name + "_batch", "batches=" + averages.length + " n=" + count
                    + " median_ns_per_call=" + averages[averages.length / 2]);
            return;
        }
        long[] times = new long[count];
        long start = System.nanoTime();
        for (int i = 0; i < count; i++) {
            long before = System.nanoTime();
            operation.run(i);
            times[i] = System.nanoTime() - before;
        }
        long elapsed = System.nanoTime() - start;
        Arrays.sort(times);
        result.putString(name, "n=" + count + " mean_us=" + elapsed / count / 1000
                + " p50_us=" + times[count / 2] / 1000 + " p95_us=" + times[count * 95 / 100] / 1000);
    }
}

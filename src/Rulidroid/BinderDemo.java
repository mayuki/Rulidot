import android.os.Binder;
import android.os.IBinder;
import android.os.Parcel;
import android.os.ParcelFileDescriptor;
import android.os.Process;
import android.os.RemoteException;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

// Two app_process64 instances talk through the image's stock servicemanager.
// ServiceManager is part of the framework but hidden from the public SDK.
public final class BinderDemo extends Binder {
    private static final String NAME = "rulidot.echo";
    private static final String DESCRIPTOR = "org.rulidot.IEcho";
    private static final int ECHO = FIRST_CALL_TRANSACTION;

    private static final int STOP = ECHO + 1;
    private final CountDownLatch stopped = new CountDownLatch(1);

    private BinderDemo() {
        attachInterface(null, DESCRIPTOR);
    }

    @Override
    protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) throws RemoteException {
        if (code == STOP) {
            data.enforceInterface(DESCRIPTOR);
            stopped.countDown();
            return true;
        }
        if (code != ECHO) return super.onTransact(code, data, reply, flags);
        data.enforceInterface(DESCRIPTOR);
        int value = data.readInt();
        // Only the client has the read end. Write through the FD delivered by Binder.
        try (ParcelFileDescriptor fd = data.readFileDescriptor();
             FileOutputStream out = new FileOutputStream(fd.getFileDescriptor())) {
            out.write(value & 255);
        } catch (IOException e) {
            throw new IllegalStateException(e);
        }
        reply.writeNoException();
        reply.writeInt(Process.myPid());
        reply.writeInt(Binder.getCallingPid());
        reply.writeInt(value + 1);
        return true;
    }

    public static void main(String[] args) throws Exception {
        Class<?> manager = Class.forName("android.os.ServiceManager");
        if (args.length == 1 && args[0].equals("server")) {
            BinderDemo service = new BinderDemo();
            manager.getMethod("addService", String.class, IBinder.class)
                    .invoke(null, NAME, service);
            if (!new File("/data/ready").createNewFile()) throw new IOException("Stale ready file");
            // app_process runs the Binder thread pool, including the one-way STOP.
            service.stopped.await();
            return;
        }

        IBinder remote = (IBinder) manager.getMethod("checkService", String.class).invoke(null, NAME);
        if (remote == null || !DESCRIPTOR.equals(remote.getInterfaceDescriptor()))
            throw new IllegalStateException("Service lookup failed");

        Parcel request = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        int pid = Process.myPid();
        int value = 1000 + pid;
        ParcelFileDescriptor[] pipe = ParcelFileDescriptor.createPipe();
        try (ParcelFileDescriptor read = pipe[0]; ParcelFileDescriptor write = pipe[1];
             FileInputStream in = new FileInputStream(read.getFileDescriptor())) {
            request.writeInterfaceToken(DESCRIPTOR);
            request.writeInt(value);
            request.writeFileDescriptor(write.getFileDescriptor());
            if (!remote.transact(ECHO, request, reply, 0))
                throw new IllegalStateException("Transaction refused");
            reply.readException();
            int server = reply.readInt();
            int caller = reply.readInt();
            int result = reply.readInt();
            if (server != Integer.parseInt(args[0]) || server == pid || caller != pid
                    || result != value + 1 || in.read() != (value & 255))
                throw new IllegalStateException("Incorrect PID, response or pipe data");
            System.out.println("Binder RPC OK: client=" + caller + " server=" + server
                    + " request=" + value + " reply=" + result + " FD transfer OK");
        } finally {
            request.recycle();
            reply.recycle();
        }

        final CountDownLatch died = new CountDownLatch(1);
        remote.linkToDeath(new IBinder.DeathRecipient() {
            public void binderDied() { died.countDown(); }
        }, 0);
        Parcel stop = Parcel.obtain();
        try {
            stop.writeInterfaceToken(DESCRIPTOR);
            if (!remote.transact(STOP, stop, null, IBinder.FLAG_ONEWAY)
                    || !died.await(10, TimeUnit.SECONDS))
                throw new IllegalStateException("No Binder death notification");
        } finally {
            stop.recycle();
        }
        System.out.println("Binder death notification OK");
        if (!new File("/data/passed").createNewFile()) throw new IOException("Stale result file");
    }
}

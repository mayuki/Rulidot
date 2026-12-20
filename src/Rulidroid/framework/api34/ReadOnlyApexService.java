import android.os.Binder;
import android.os.IBinder;
import android.os.Parcel;
import android.os.Parcelable;
import android.os.RemoteException;

import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.concurrent.CountDownLatch;

// API 34 PackageManager discovers apex-system-service declarations by scanning
// the preinstalled archives returned by IApexService. Only the boot script
// mounts payloads. No package or path can be supplied over Binder.
public final class ReadOnlyApexService extends Binder {
    private static final String DESCRIPTOR = "android.apex.IApexService";
    private final Map<Integer, String> calls = new HashMap<>();
    private final Map<String, Parcelable> active = new LinkedHashMap<>();

    private ReadOnlyApexService(String[] packages) throws Exception {
        attachInterface(null, DESCRIPTOR);
        Class<?> stub = Class.forName(DESCRIPTOR + "$Stub");
        for (String method : new String[] {"getActivePackages", "getAllPackages", "getActivePackage",
                "getSessions", "markBootCompleted", "destroyCeSnapshotsNotSpecified"}) {
            Field field;
            try {
                field = stub.getDeclaredField("TRANSACTION_" + method);
            } catch (NoSuchFieldException e) {
                // Android 17 removed only the single-package lookup.
                if ("getActivePackage".equals(method)) continue;
                throw e;
            }
            field.setAccessible(true);
            calls.put(field.getInt(null), method);
        }
        if (packages.length == 0 || packages.length % 2 != 0)
            throw new IllegalArgumentException("Expected mounted APEX names and archives");
        for (int i = 0; i < packages.length; i += 2) {
            String name = packages[i], path = packages[i + 1];
            if (!name.matches("com[.]android([.][a-zA-Z0-9_]+)+") || active.containsKey(name)
                    || !path.matches("/system/apex/[a-zA-Z0-9_.]+[.]c?apex") || !new File(path).isFile())
                throw new IOException("Invalid mounted APEX: " + name + " " + path);
            try (InputStream input = new FileInputStream("/apex/" + name + "/apex_manifest.pb")) {
                active.put(name, readInfo(input, name, path));
            }
        }
    }

    // Use the image's hidden protobuf reader and Parcelable, as the public
    // SDK used to build this helper doesn't include either of these types.
    private static Parcelable readInfo(InputStream input, String expected, String path) throws Exception {
        Class<?> proto = Class.forName("android.util.proto.ProtoInputStream");
        Object manifest = proto.getConstructor(InputStream.class).newInstance(input);
        Method next = proto.getMethod("nextField");
        Method string = proto.getMethod("readString", long.class);
        String name = null, versionName = "";
        long version = 0;
        // system/apex/proto/apex_manifest.proto. nextField skips unread fields.
        for (int field; (field = (int) next.invoke(manifest)) != -1;) {
            switch (field) {
                case 1: name = (String) string.invoke(manifest, 0x10900000001L); break;
                case 2: version = (long) proto.getMethod("readLong", long.class)
                        .invoke(manifest, 0x10300000002L); break;
                case 5: versionName = (String) string.invoke(manifest, 0x10900000005L); break;
            }
        }
        if (!expected.equals(name) || version <= 0)
            throw new IOException("APEX manifest mismatch for " + path + ": " + name + "@" + version);
        Class<?> info = Class.forName("android.apex.ApexInfo");
        Parcelable entry = (Parcelable) info.getConstructor().newInstance();
        info.getField("moduleName").set(entry, name);
        info.getField("modulePath").set(entry, path);
        info.getField("preinstalledModulePath").set(entry, path);
        info.getField("versionCode").setLong(entry, version);
        info.getField("versionName").set(entry, versionName);
        info.getField("isFactory").setBoolean(entry, true);
        info.getField("isActive").setBoolean(entry, true);
        return entry;
    }

    @Override
    protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) throws RemoteException {
        String method = calls.get(code);
        if (method == null) return super.onTransact(code, data, reply, flags);
        data.enforceInterface(DESCRIPTOR);
        int uid = Binder.getCallingUid();
        if (uid != 1000 && uid != 0) throw new SecurityException("Unexpected APEX caller");
        switch (method) {
            case "getActivePackages":
            case "getAllPackages":
                reply.writeNoException();
                reply.writeTypedArray(active.values().toArray(new Parcelable[0]), 0);
                break;
            case "getActivePackage":
                Parcelable entry = active.get(data.readString());
                reply.writeNoException();
                reply.writeInt(entry == null ? 0 : 1);
                if (entry != null) entry.writeToParcel(reply, 0);
                break;
            case "getSessions":
                reply.writeNoException();
                reply.writeInt(0); // Empty ApexSessionInfo[].
                break;
            case "destroyCeSnapshotsNotSpecified":
                // User unlock. This image has no APEX rollback snapshots to prune.
                data.readInt();
                data.createIntArray();
                reply.writeNoException();
                break;
            case "markBootCompleted":
                // No staged sessions to commit on a successful boot.
                reply.writeNoException();
                break;
            default: return false;
        }
        return true;
    }

    public static void main(String[] args) throws Exception {
        try {
            register(args);
        } catch (Exception e) {
            // app_process sends uncaught exceptions to logd, which isn't running yet.
            e.printStackTrace(System.err);
            System.exit(1);
        }
    }

    private static void register(String[] args) throws Exception {
        ReadOnlyApexService service = new ReadOnlyApexService(args);
        Class.forName("android.os.ServiceManager").getMethod("addService", String.class, IBinder.class)
                .invoke(null, "apexservice", service);
        System.out.println("Read-only APEX service: " + service.active.size() + " mounted modules");
        new File("/run/android/apex.ready").createNewFile();
        new CountDownLatch(1).await();
    }
}

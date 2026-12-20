import android.os.Binder;
import android.os.IBinder;
import android.os.Parcel;
import android.os.RemoteException;

import java.io.File;
import java.lang.reflect.Field;
import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.CountDownLatch;

// Minimal API 34 netd protocol for the guest with optional preconfigured eth0.
public final class OfflineNetd extends Binder {
    private static final String NETD = "android.net.INetd";
    private static final String DNS = "android.net.IDnsResolver";
    private static final String CONNECTIVITY = "android.net.IConnectivityManager";
    private final String descriptor;
    private final int list, subscribe;
    private static final boolean ETHERNET = "1".equals(System.getenv("network"));
    private static volatile int networkId;
    private final Map<Integer, String> linkCalls = new HashMap<>();
    private IBinder listener;

    private OfflineNetd(String descriptor) throws Exception {
        this.descriptor = descriptor;
        attachInterface(null, descriptor);
        // The SDK module's repackaged IDnsResolver has its constants inlined.
        // API 34's registerUnsolicitedEventListener uses transaction 13.
        list = NETD.equals(descriptor) ? transaction("interfaceGetList") : -1;
        subscribe = NETD.equals(descriptor) ? transaction("registerUnsolicitedEventListener") : 13;
        if (ETHERNET && NETD.equals(descriptor)) {
            for (String name : new String[] {"networkCreate", "networkSetDefault",
                    "networkAddInterface", "networkAddRouteParcel"})
                linkCalls.put(transaction(name), name);
        } else if (ETHERNET) {
            linkCalls.put(8, "createNetworkCache");
            linkCalls.put(3, "setResolverConfiguration");
        }
    }

    private static int transaction(String method) throws Exception {
        Field field = Class.forName(NETD + "$Stub").getDeclaredField("TRANSACTION_" + method);
        field.setAccessible(true);
        return field.getInt(null);
    }

    // The VM owns the single static route and resolver. Acknowledge their
    // registration only for the network allocated by ConnectivityService.
    // This does not support changing routes or adding a second network.
    private boolean registerLink(String method, Parcel data) {
        if (method.equals("networkCreate") || method.equals("setResolverConfiguration")) {
            // Both API 34 typed parcels start with presence, size and netId.
            if (data.readInt() != 1 || data.readInt() < 8) return false;
        }
        int id = data.readInt();
        if (id <= 0) return false;
        if (method.equals("networkCreate") && networkId == 0) networkId = id;
        if (id != networkId) return false;
        if (method.equals("networkAddInterface") && !"eth0".equals(data.readString())) return false;
        System.out.println("Ethernet " + method + " network=" + id);
        return true;
    }

    @Override
    protected synchronized boolean onTransact(int code, Parcel data, Parcel reply, int flags)
            throws RemoteException {
        String link = linkCalls.get(code);
        if ((list < 0 || code != list) && code != subscribe && link == null) {
            // Includes Binder's descriptor query and unsupported policy operations.
            return super.onTransact(code, data, reply, flags);
        }
        data.enforceInterface(descriptor);
        int uid = Binder.getCallingUid();
        // The SDK NetworkStack process (AID_NETWORK_STACK) registers its own listener.
        if (uid != 0 && uid != 1000 && !(uid == 1073 && code == subscribe && NETD.equals(descriptor)))
            throw new SecurityException("Unexpected network Binder caller");
        if (link != null && (uid != 1000 || !registerLink(link, data))) return false;
        if (code == subscribe) {
            listener = data.readStrongBinder();
            if (listener == null) throw new IllegalArgumentException("Missing listener");
        }
        reply.writeNoException();
        if (link != null) return true;
        if (code == list) reply.writeStringArray(ETHERNET ? new String[]{"eth0"} : new String[0]);
        System.out.println((ETHERNET ? "Ethernet " : "Offline ") + descriptor
                + " pid=" + Binder.getCallingPid() + " uid=" + uid
                + (code == list ? " interfaceGetList" : " registerUnsolicitedEventListener"));
        return true;
    }

    private static Object proxy(String name, String descriptor) throws Exception {
        IBinder binder = (IBinder) Class.forName("android.os.ServiceManager")
                .getMethod("checkService", String.class).invoke(null, name);
        if (binder == null || !descriptor.equals(binder.getInterfaceDescriptor()))
            throw new IllegalStateException("Missing " + name);
        return Class.forName(descriptor + "$Stub").getMethod("asInterface", IBinder.class).invoke(null, binder);
    }

    private static void check() throws Exception {
        Object netd = proxy("netd", NETD);
        String[] interfaces = (String[]) Class.forName(NETD).getMethod("interfaceGetList").invoke(netd);
        if (interfaces == null || interfaces.length != 0) throw new IllegalStateException("Unexpected interfaces");

        // This is the SDK's ConnectivityService in system_server, queried
        // through its own generated AIDL proxy from a separate process.
        Object service = proxy("connectivity", CONNECTIVITY);
        Class<?> cm = Class.forName(CONNECTIVITY);
        Object active = cm.getMethod("getActiveNetwork").invoke(service);
        Object[] networks = (Object[]) cm.getMethod("getAllNetworks").invoke(service);
        if (active != null || networks == null || networks.length != 0)
            throw new IllegalStateException("Unexpected network");
        System.out.println("ConnectivityService OK: interfaces=0 networks=0 active=null");
    }

    public static void main(String[] args) throws Exception {
        if (args.length == 1 && args[0].equals("check")) {
            check();
            return;
        }
        java.lang.reflect.Method add = Class.forName("android.os.ServiceManager")
                .getMethod("addService", String.class, IBinder.class);
        add.invoke(null, "netd", new OfflineNetd(NETD));
        add.invoke(null, "dnsresolver", new OfflineNetd(DNS));
        if (!new File("/data/netd.ready").createNewFile()) throw new IllegalStateException("Stale netd state");
        new CountDownLatch(1).await();
    }
}

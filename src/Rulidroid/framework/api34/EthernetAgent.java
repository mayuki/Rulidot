import android.content.Context;
import android.net.ConnectivityManager;
import android.net.IpPrefix;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkAgent;
import android.net.NetworkAgentConfig;
import android.net.NetworkCapabilities;
import android.net.NetworkScore;
import android.net.RouteInfo;
import android.net.Uri;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.SystemClock;

import java.io.File;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;

// Privileged app_process helper for the pinned API 34 image. The VM already
// configured this interface. Publish its link to the SDK's ConnectivityService.
public final class EthernetAgent extends NetworkAgent {
    private static final String IFACE = "eth0";

    private EthernetAgent(Context context, Looper looper, LinkProperties link) {
        super(context, looper, "RulidotEthernet",
                new NetworkCapabilities.Builder()
                        .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
                        .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                        .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
                        .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VCN_MANAGED)
                        .build(),
                link, new NetworkScore.Builder().setLegacyInt(70).build(),
                new NetworkAgentConfig.Builder().setLegacyType(ConnectivityManager.TYPE_ETHERNET)
                        .setLegacyTypeName("Ethernet").setLegacyExtraInfo(IFACE).build(), null);
    }

    private static LinkProperties linkProperties(String gateway, String dns) throws Exception {
        NetworkInterface iface = NetworkInterface.getByName(IFACE);
        if (iface == null || !iface.isUp()) throw new IllegalStateException("eth0 is down");
        LinkProperties link = new LinkProperties();
        link.setInterfaceName(IFACE);
        link.setMtu(iface.getMTU());
        for (InterfaceAddress address : iface.getInterfaceAddresses()) {
            if (!(address.getAddress() instanceof Inet4Address)) continue;
            int prefix = address.getNetworkPrefixLength();
            link.addLinkAddress(new LinkAddress(address.getAddress(), prefix));
            link.addRoute(new RouteInfo(new IpPrefix(address.getAddress(), prefix), null,
                    IFACE, RouteInfo.RTN_UNICAST));
        }
        if (link.getLinkAddresses().isEmpty()) throw new IllegalStateException("No eth0 IPv4 address");
        link.addRoute(new RouteInfo(new IpPrefix("0.0.0.0/0"), InetAddress.getByName(gateway),
                IFACE, RouteInfo.RTN_UNICAST));
        link.addDnsServer(InetAddress.getByName(dns));
        return link;
    }

    @Override public void onNetworkUnwanted() {
        unregister();
    }

    @Override public void onValidationStatus(int status, Uri redirect) {
        System.out.println("Ethernet network=" + getNetwork() + " validated=" +
                (status == VALIDATION_STATUS_VALID));
    }

    public static void main(String[] args) throws Exception {
        if (Looper.getMainLooper() == null) Looper.prepareMainLooper();
        Class<?> activityThread = Class.forName("android.app.ActivityThread");
        Object thread = activityThread.getMethod("systemMain").invoke(null);
        Context context = (Context) activityThread.getMethod("getSystemContext").invoke(thread);
        ConnectivityManager cm = (ConnectivityManager) context.getSystemService(Context.CONNECTIVITY_SERVICE);
        HandlerThread handler = new HandlerThread("ethernet");
        handler.start();
        LinkProperties link = linkProperties(args[0], args[1]);
        EthernetAgent agent = new EthernetAgent(context, handler.getLooper(), link);
        Network network = agent.register();
        System.out.println("Ethernet registered network=" + network + " " + link);
        agent.markConnected();
        long until = SystemClock.elapsedRealtime() + 15000;
        while (!network.equals(cm.getActiveNetwork())) {
            if (SystemClock.elapsedRealtime() >= until)
                throw new IllegalStateException("Ethernet did not become the default network");
            SystemClock.sleep(50);
        }
        System.out.println("ConnectivityService default network=" + network + " " +
                cm.getNetworkCapabilities(network));
        if (!new File("/data/ethernet.ready").createNewFile())
            throw new IllegalStateException("Stale Ethernet state");
        Looper.loop();
    }
}

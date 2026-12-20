// The package and method signatures must match the API 34 tethering module.
// This class is used by the host test only. It is never included in classes.dex.
package android.net.connectivity.com.android.net.module.util;

import java.util.Arrays;

public class BpfMap {
    static native int nativeBpfFdGet(String path, int mode, int keySize, int valueSize);
    static native boolean nativeFindMapEntry(int fd, byte[] key, byte[] value);
    static native boolean nativeDeleteMapEntry(int fd, byte[] key);
    static native boolean nativeGetNextMapKey(int fd, byte[] key, byte[] next);
    static native void nativeWriteToMapEntry(int fd, byte[] key, byte[] value, int flags);

    public static void main(String[] args) {
        System.load(args[0]);
        int fd = nativeBpfFdGet("one", 0, 2, 2);
        int other = nativeBpfFdGet("two", 0, 2, 2);
        assert fd >= 0 && other >= 0 && fd != other;
        byte[] key = {1, 2}, value = {3, 4}, out = new byte[2];
        assert !nativeFindMapEntry(fd, key, out);
        nativeWriteToMapEntry(fd, key, value, 1);
        assert nativeFindMapEntry(fd, key, out) && Arrays.equals(value, out);
        assert !nativeFindMapEntry(other, key, out);
        nativeWriteToMapEntry(fd, key, key, 2);
        assert nativeFindMapEntry(fd, key, out) && Arrays.equals(out, key);
        assert nativeGetNextMapKey(fd, null, out) && Arrays.equals(key, out);
        assert !nativeGetNextMapKey(fd, key, out);
        assert nativeDeleteMapEntry(fd, key) && !nativeDeleteMapEntry(fd, key);
        assert !nativeGetNextMapKey(fd, null, out);
        byte[] chunk = new byte[128 * Long.BYTES], copy = new byte[chunk.length];
        chunk[chunk.length - 1] = 17;
        nativeWriteToMapEntry(fd, key, chunk, 1);
        assert nativeFindMapEntry(fd, key, copy) && Arrays.equals(chunk, copy);
        int config = nativeBpfFdGet("/sys/fs/bpf/netd_shared/map_netd_configuration_map", 0, 4, 4);
        byte[] index = new byte[4], flags = {1, 2, 3, 4};
        assert nativeFindMapEntry(config, index, flags) && Arrays.equals(flags, new byte[4]);
        index[0] = 1;
        assert nativeFindMapEntry(config, index, flags);
        index[0] = 2;
        assert !nativeFindMapEntry(config, index, flags);
        int saver = nativeBpfFdGet("/sys/fs/bpf/netd_shared/map_netd_data_saver_enabled_map", 0, 4, 1);
        byte[] enabled = {1};
        assert nativeFindMapEntry(saver, new byte[4], enabled) && enabled[0] == 0;
        System.out.println("Offline map JNI OK: insert, lookup, FD isolation, update, iteration, delete");
    }
}

import android.graphics.Bitmap;
import android.net.LocalSocket;
import android.net.LocalSocketAddress;

import java.io.Closeable;
import java.io.DataInputStream;
import java.io.File;
import java.io.FileDescriptor;
import java.io.IOException;
import java.io.OutputStream;
import java.io.RandomAccessFile;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.IntBuffer;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;

// Tiny fixed-size xdg-shell client. Android M has SCM_RIGHTS via LocalSocket,
// so the normal Debian wlandr and kwshm path can consume an Android bitmap.
final class Wayland implements Closeable {
    private static final int DISPLAY = 1, REGISTRY = 2, SYNC = 3, COMPOSITOR = 4, SHM = 5,
            WM = 6, SEAT = 7, POINTER = 8, SURFACE = 9, XDG = 10, TOP = 11, POOL = 12, BUFFER = 13,
            DECORATIONS = 14, FRAME = 15;
    private final LocalSocket socket = new LocalSocket();
    private final DataInputStream input;
    private final OutputStream output;
    private final Bitmap bitmap;
    private final int width, height;
    private final int[] pixels;
    private final IntBuffer shared;
    private boolean busy, dirty, configured, pointer;
    private int opcode;
    int x, y;
    private final ByteBuffer message = ByteBuffer.allocate(512).order(ByteOrder.nativeOrder());

    Wayland(String path, Bitmap image) throws IOException {
        bitmap = image;
        width = image.getWidth();
        height = image.getHeight();
        pixels = new int[width * height];
        socket.connect(new LocalSocketAddress(path, LocalSocketAddress.Namespace.FILESYSTEM));
        input = new DataInputStream(socket.getInputStream());
        output = socket.getOutputStream();
        send(DISPLAY, 1, REGISTRY);
        send(DISPLAY, 0, SYNC);
        boolean[] bound = new boolean[DECORATIONS + 1];
        while (true) {
            int id = receive();
            if (id == SYNC) break;
            if (id != REGISTRY || opcode != 0) continue;
            int name = message.getInt();
            String iface = readString();
            int object;
            switch (iface) {
                case "wl_compositor": object = COMPOSITOR; break;
                case "wl_shm": object = SHM; break;
                case "xdg_wm_base": object = WM; break;
                case "wl_seat": object = SEAT; break;
                case "zxdg_decoration_manager_v1": object = DECORATIONS; break;
                default: continue;
            }
            if (!bound[object]) {
                send(REGISTRY, 0, name, iface, 1, object);
                bound[object] = true;
            }
        }
        if (!bound[COMPOSITOR] || !bound[SHM] || !bound[WM] || !bound[SEAT])
            throw new IOException("Missing Wayland globals");
        send(COMPOSITOR, 0, SURFACE);
        send(WM, 2, XDG, SURFACE);
        send(XDG, 1, TOP);
        if (bound[DECORATIONS]) {
            send(DECORATIONS, 1, FRAME, TOP);
            send(FRAME, 1, 2); // host window frame
        }
        send(TOP, 2, "Android on Rulidot");
        send(TOP, 7, width, height); // max_size
        send(TOP, 8, width, height); // min_size
        send(SURFACE, 6); // empty commit requests initial configure

        File file = File.createTempFile("android", ".shm", new File("/dev/shm"));
        try (RandomAccessFile pool = new RandomAccessFile(file, "rw")) {
            if (!file.delete()) throw new IOException("Cannot unlink shm file");
            int size = pixels.length * 4;
            pool.setLength(size);
            shared = pool.getChannel().map(FileChannel.MapMode.READ_WRITE, 0, size)
                    .order(ByteOrder.nativeOrder()).asIntBuffer();
            socket.setFileDescriptorsForSend(new FileDescriptor[]{pool.getFD()});
            send(SHM, 0, POOL, size);
            socket.setFileDescriptorsForSend(null);
        }
        send(POOL, 0, BUFFER, 0, width, height, width * 4, 0); // ARGB8888
        send(POOL, 1);
    }

    void present() throws IOException {
        if (busy) {
            dirty = true;
            return;
        }
        bitmap.getPixels(pixels, 0, width, 0, 0, width, height);
        shared.rewind();
        shared.put(pixels);
        send(SURFACE, 1, BUFFER, 0, 0);
        send(SURFACE, 2, 0, 0, width, height);
        send(SURFACE, 6);
        busy = true;
        dirty = false;
    }

    boolean nextClick() throws IOException {
        for (;;) {
            int id = receive();
            if (id == WM && opcode == 0) send(WM, 3, message.getInt()); // pong
            if (id == TOP && opcode == 1) return false;
            if (id == XDG && opcode == 0) {
                send(XDG, 4, message.getInt()); // ack_configure
                if (!configured) present();
                configured = true;
            }
            if (id == BUFFER && opcode == 0) {
                busy = false;
                if (dirty) present();
            }
            if (id == SEAT && opcode == 0 && !pointer && (message.getInt() & 1) != 0) {
                send(SEAT, 0, POINTER);
                pointer = true;
            }
            if (configured && id == POINTER) {
                // wl_pointer.enter and motion end in two 24.8 fixed-point coordinates.
                if (opcode == 0 || opcode == 2) {
                    x = message.getInt(message.limit() - 8) >> 8;
                    y = message.getInt(message.limit() - 4) >> 8;
                }
                // button(serial, time, BTN_LEFT, pressed)
                if (opcode == 3 && message.getInt(16) == 0x110 && message.getInt(20) == 1) return true;
            }
        }
    }

    private void send(int id, int op, Object... args) throws IOException {
        ByteBuffer out = ByteBuffer.allocate(256).order(ByteOrder.nativeOrder());
        out.putInt(id).putInt(0);
        for (Object arg : args) {
            if (arg instanceof Integer) out.putInt((Integer) arg);
            else {
                byte[] bytes = ((String) arg).getBytes(StandardCharsets.UTF_8);
                out.putInt(bytes.length + 1).put(bytes).put((byte) 0);
                while ((out.position() & 3) != 0) out.put((byte) 0);
            }
        }
        out.putInt(4, out.position() << 16 | op);
        output.write(out.array(), 0, out.position());
    }

    private int receive() throws IOException {
        message.clear();
        input.readFully(message.array(), 0, 8);
        int id = message.getInt();
        int header = message.getInt();
        int size = header >>> 16;
        opcode = header & 0xffff;
        if (size < 8 || size > message.capacity()) throw new IOException("Invalid event size " + size);
        message.limit(size);
        input.readFully(message.array(), 8, size - 8);
        if (id == DISPLAY && opcode == 0)
            throw new IOException("Wayland error on " + message.getInt() + " (" + message.getInt() + ") " + readString());
        return id;
    }

    private String readString() {
        int length = message.getInt();
        return new String(message.array(), message.position(), length - 1, StandardCharsets.UTF_8);
    }

    public void close() throws IOException {
        socket.close();
    }
}

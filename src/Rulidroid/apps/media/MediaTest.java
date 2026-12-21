package org.rulidot.media;

import android.app.Activity;
import android.app.Instrumentation;
import android.media.Image;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import android.media.MediaMetadataRetriever;
import android.media.MediaPlayer;
import android.os.Bundle;
import android.util.Base64;
import android.util.Log;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

// Exercise Android's own extractor and decoders from an unprivileged app.
// Make the fixtures locally so the test works offline and after resume.
public final class MediaTest extends Instrumentation {
    @Override public void onCreate(Bundle args) { start(); }

    @Override public void onStart() {
        Bundle results = new Bundle();
        try {
            checkWave();
            checkAudio();
            checkVideo();
            results.putString("media", "WAV G711 VP8 MediaPlayer");
            finish(Activity.RESULT_OK, results);
        } catch (Throwable t) {
            results.putString("error", Log.getStackTraceString(t));
            finish(Activity.RESULT_CANCELED, results);
        }
    }

    private void checkWave() throws Exception {
        // 100 ms of 8 kHz mono PCM. The host checks for the 500 Hz tone
        // after Android's mixing, volume adjustment and resampling.
        File file = new File(getTargetContext().getCacheDir(), "test.wav");
        ByteBuffer wav = ByteBuffer.allocate(44 + 1600).order(ByteOrder.LITTLE_ENDIAN);
        wav.put("RIFF".getBytes("US-ASCII")).putInt(wav.capacity() - 8);
        wav.put("WAVEfmt ".getBytes("US-ASCII")).putInt(16).putShort((short)1).putShort((short)1);
        wav.putInt(8000).putInt(16000).putShort((short)2).putShort((short)16);
        wav.put("data".getBytes("US-ASCII")).putInt(1600).putShort((short)1234);
        for (int i = 1; i < 800; i++) wav.putShort((short)(6000 * Math.sin(i * Math.PI / 8)));
        try (FileOutputStream stream = new FileOutputStream(file)) {
            stream.write(wav.array());
        }
        try (FileInputStream input = new FileInputStream(file)) {
            MediaExtractor extractor = new MediaExtractor();
            try {
                extractor.setDataSource(input.getFD());
                MediaFormat format = extractor.getTrackFormat(0);
                if (!"audio/raw".equals(format.getString(MediaFormat.KEY_MIME))
                        || format.getInteger(MediaFormat.KEY_SAMPLE_RATE) != 8000)
                    throw new AssertionError(format);
                extractor.selectTrack(0);
                ByteBuffer bytes = ByteBuffer.allocate(1600).order(ByteOrder.LITTLE_ENDIAN);
                if (extractor.readSampleData(bytes, 0) < 2 || bytes.getShort(0) != 1234)
                    throw new AssertionError("WAV sample");
            } finally { extractor.release(); }

            MediaMetadataRetriever metadata = new MediaMetadataRetriever();
            try {
                metadata.setDataSource(input.getFD());
                String duration = metadata.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION);
                if (!"100".equals(duration)) throw new AssertionError("WAV duration " + duration);
            } finally { metadata.release(); }

            MediaPlayer player = new MediaPlayer();
            try {
                ArrayBlockingQueue<String> events = new ArrayBlockingQueue<>(1);
                player.setOnErrorListener(new MediaPlayer.OnErrorListener() {
                    @Override public boolean onError(MediaPlayer mp, int what, int extra) {
                        events.offer("error " + what + ", " + extra);
                        return true;
                    }
                });
                player.setOnCompletionListener(new MediaPlayer.OnCompletionListener() {
                    @Override public void onCompletion(MediaPlayer mp) { events.offer("complete"); }
                });
                player.setOnPreparedListener(new MediaPlayer.OnPreparedListener() {
                    @Override public void onPrepared(MediaPlayer mp) { mp.start(); }
                });
                player.setDataSource(input.getFD());
                player.prepareAsync();
                String event = events.poll(5, TimeUnit.SECONDS);
                if (!"complete".equals(event)) throw new AssertionError("MediaPlayer " + event);
            } finally { player.release(); }
        } finally { file.delete(); }
    }

    private static int decode(MediaCodec codec, MediaFormat format, byte[] sample)
            throws Exception {
        codec.configure(format, null, null, 0);
        codec.start();
        int input = codec.dequeueInputBuffer(3000000);
        if (input < 0) throw new AssertionError(codec.getName() + " input timeout");
        codec.getInputBuffer(input).put(sample);
        codec.queueInputBuffer(input, 0, sample.length, 0, MediaCodec.BUFFER_FLAG_END_OF_STREAM);
        MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
        for (int i = 0; i < 10; i++) {
            int output = codec.dequeueOutputBuffer(info, 500000);
            if (output >= 0) return output;
        }
        throw new AssertionError(codec.getName() + " output timeout");
    }

    private static void checkAudio() throws Exception {
        String mime = "audio/g711-mlaw";
        MediaCodec codec = MediaCodec.createDecoderByType(mime);
        try {
            byte[] data = new byte[160];
            for (int i = 0; i < data.length; i += 2) data[i] = (byte)0x80;
            int output = decode(codec, MediaFormat.createAudioFormat(mime, 8000, 1), data);
            ByteBuffer pcm = codec.getOutputBuffer(output).order(ByteOrder.LITTLE_ENDIAN);
            if (pcm.remaining() != 320) throw new AssertionError("PCM length " + pcm.remaining());
            while (pcm.hasRemaining()) {
                if (pcm.getShort() != 32124 || pcm.getShort() != -32124)
                    throw new AssertionError("G.711 sample");
            }
            codec.releaseOutputBuffer(output, false);
        } finally { codec.release(); }
    }

    private static void checkVideo() throws Exception {
        // The VP8 chunk of a solid red 64x64 Bitmap compressed as WebP at quality 80.
        byte[] frame = Base64.decode("EAQAnQEqQABAAD5tNphJJCMioSIIAIANiWkAdgD8AAAgbqagCvELcgAA"
                + "/vCbQ//+QXLC65Gv//yA/5Af8gP/498W46PHEIAAAAA=", Base64.DEFAULT);
        String mime = "video/x-vnd.on2.vp8";
        MediaFormat format = MediaFormat.createVideoFormat(mime, 64, 64);
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible);
        MediaCodec codec = MediaCodec.createDecoderByType(mime);
        try {
            int output = decode(codec, format, frame);
            try (Image image = codec.getOutputImage(output)) {
                int y = image.getPlanes()[0].getBuffer().get() & 255;
                int v = image.getPlanes()[2].getBuffer().get() & 255;
                if (image.getWidth() != 64 || image.getHeight() != 64 || y < 70 || y > 90 || v < 220)
                    throw new AssertionError("VP8 red Y=" + y + " V=" + v);
            }
            codec.releaseOutputBuffer(output, false);
        } finally { codec.release(); }
    }
}

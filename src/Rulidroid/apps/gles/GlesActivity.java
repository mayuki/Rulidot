package org.rulidot.gles;

import android.app.Activity;
import android.opengl.GLSurfaceView;
import android.os.Bundle;
import android.util.Log;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.FloatBuffer;
import java.util.Arrays;
import javax.microedition.khronos.egl.EGLConfig;
import javax.microedition.khronos.opengles.GL10;
import static android.opengl.GLES20.*;

// Ordinary window surface. No native code or knowledge of the host.
public final class GlesActivity extends Activity implements GLSurfaceView.Renderer {
    private GLSurfaceView view;
    private int tint, phase, width, height;
    private volatile boolean orange;
    private boolean measured;
    private final ByteBuffer pixel = ByteBuffer.allocateDirect(4);
    private final FloatBuffer triangle = ByteBuffer.allocateDirect(24)
            .order(ByteOrder.nativeOrder()).asFloatBuffer();

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        view = new GLSurfaceView(this);
        view.setEGLContextClientVersion(2);
        view.setRenderer(this);
        view.setRenderMode(GLSurfaceView.RENDERMODE_WHEN_DIRTY);
        view.setOnClickListener(new android.view.View.OnClickListener() {
            @Override public void onClick(android.view.View v) {
                orange = !orange;
                view.requestRender();
            }
        });
        setContentView(view);
    }

    @Override protected void onPause() { view.onPause(); super.onPause(); }
    @Override protected void onResume() { super.onResume(); view.onResume(); }

    private static int shader(int type, String source) {
        int id = glCreateShader(type);
        glShaderSource(id, source);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) throw new IllegalStateException(glGetShaderInfoLog(id));
        return id;
    }

    @Override public void onSurfaceCreated(GL10 gl, EGLConfig config) {
        Log.i("RulidroidGL", "renderer " + glGetString(GL_RENDERER) + " / " + glGetString(GL_VERSION));
        int program = glCreateProgram();
        glAttachShader(program, shader(GL_VERTEX_SHADER,
                "attribute vec2 p; varying vec2 uv; void main(){uv=p; gl_Position=vec4(p,0.,1.);}"));
        glAttachShader(program, shader(GL_FRAGMENT_SHADER,
                "precision highp float; varying vec2 uv; uniform vec3 tint; uniform float phase;" +
                "void main(){vec2 q=uv; for(int i=0;i<8;++i) q+=0.07*sin(7.*q.yx+phase);" +
                "gl_FragColor=vec4(tint*(0.85+0.15*cos(28.*length(q))),1.);}"));
        glBindAttribLocation(program, 0, "p");
        glLinkProgram(program);
        int[] ok = new int[1];
        glGetProgramiv(program, GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) throw new IllegalStateException(glGetProgramInfoLog(program));
        glUseProgram(program);
        tint = glGetUniformLocation(program, "tint");
        phase = glGetUniformLocation(program, "phase");
        glEnableVertexAttribArray(0);
        triangle.put(new float[] {-.88f, -.48f, .88f, -.48f, 0, .52f}).rewind();
        glVertexAttribPointer(0, 2, GL_FLOAT, false, 0, triangle);
        glClearColor(.04f, .08f, .14f, 1);
    }

    @Override public void onSurfaceChanged(GL10 gl, int w, int h) {
        width = w;
        height = h;
        glViewport(0, 0, w, h);
    }

    private void draw(float angle) {
        glClear(GL_COLOR_BUFFER_BIT);
        glUniform1f(phase, angle);
        glDrawArrays(GL_TRIANGLES, 0, 3);
    }

    @Override public void onDrawFrame(GL10 gl) {
        if (!measured) {
            glUniform3f(tint, .12f, .87f, 1);
            // Include a synchronous pixel read. Do not count shader warmup,
            // swap interval or display composition in this measurement.
            long[] ns = new long[31];
            for (int i = -5; i < ns.length; ++i) {
                long start = System.nanoTime();
                draw(i * .1f);
                glReadPixels(width/2, height/2, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, pixel);
                long elapsed = System.nanoTime() - start;
                if (glGetError() != GL_NO_ERROR || (pixel.get(0) & 255) >= 50 || (pixel.get(2) & 255) < 160)
                    throw new IllegalStateException("Incorrect triangle readback");
                if (i >= 0) ns[i] = elapsed;
            }
            Arrays.sort(ns);
            Log.i("RulidroidGL", "draw+read " + width + "x" + height + " n=31 p50_us=" +
                    ns[15]/1000 + " p95_us=" + ns[29]/1000);
            measured = true;
        }
        if (orange) glUniform3f(tint, 1, .52f, .14f);
        else glUniform3f(tint, .12f, .87f, 1);
        draw(0);
    }
}

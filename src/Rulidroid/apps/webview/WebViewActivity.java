package org.rulidot.webview;

import android.app.Activity;
import android.graphics.Bitmap;
import android.net.Uri;
import android.os.Bundle;
import android.os.Process;
import android.text.TextUtils;
import android.util.Log;
import android.view.Gravity;
import android.view.View;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

// A public-API WebView with its own network requests and navigation history.
public final class WebViewActivity extends Activity {
    private static final String TAG = "RulidotWebView";
    private static final String HOME = "https://www.iana.org/help/example-domains";
    private static final int INK = 0xff10202a, MINT = 0xff7de8c3;
    private WebView page;
    private TextView address, title, back;
    private boolean failed;

    private TextView label(String text, int color) {
        TextView view = new TextView(this);
        view.setText(text);
        view.setTextSize(16);
        view.setSingleLine();
        view.setEllipsize(TextUtils.TruncateAt.END);
        view.setTextColor(color);
        view.setGravity(Gravity.CENTER_VERTICAL);
        view.setPadding(24, 0, 24, 0);
        return view;
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        getWindow().setStatusBarColor(INK);
        LinearLayout layout = new LinearLayout(this);
        layout.setOrientation(LinearLayout.VERTICAL);
        layout.setBackgroundColor(INK);
        LinearLayout bar = new LinearLayout(this);
        back = label("Back", MINT);
        back.setEnabled(false);
        back.setAlpha(0.4f);
        back.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) {
                if (page.canGoBack()) page.goBack();
            }
        });
        TextView reload = label("Reload", MINT);
        reload.setOnClickListener(new View.OnClickListener() {
            @Override public void onClick(View v) { page.reload(); }
        });
        LinearLayout location = new LinearLayout(this);
        location.setOrientation(LinearLayout.VERTICAL);
        location.setGravity(Gravity.CENTER_VERTICAL);
        title = label("Loading…", 0xfff3f9f8);
        address = label(Uri.parse(HOME).getHost(), 0xffb5c6ca);
        address.setTextSize(13);
        location.addView(title, -1, -2);
        location.addView(address, -1, -2);
        bar.addView(back, -2, -1);
        bar.addView(location, new LinearLayout.LayoutParams(0, -1, 1));
        bar.addView(reload, -2, -1);
        layout.addView(bar, -1, 84);

        Log.i(TAG, "Creating WebView PID=" + Process.myPid() + " UID=" + Process.myUid());
        page = new WebView(this);
        WebSettings settings = page.getSettings();
        settings.setAllowFileAccess(false);
        settings.setAllowContentAccess(false);
        settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);
        settings.setUseWideViewPort(true);
        settings.setLoadWithOverviewMode(true);
        page.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView view, String url) {
                Uri uri = Uri.parse(url);
                if ("https".equals(uri.getScheme()) && "www.iana.org".equals(uri.getHost())) return false;
                Toast.makeText(WebViewActivity.this, "This demo only opens www.iana.org over HTTPS.",
                        Toast.LENGTH_SHORT).show();
                return true;
            }

            @Override public void onPageStarted(WebView view, String url, Bitmap icon) {
                failed = false;
                title.setText("Loading…");
                address.setText(Uri.parse(url).getHost());
                Log.i(TAG, "Start " + url);
            }

            @Override public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
                if (request.isForMainFrame()) fail(error.getDescription().toString());
            }

            @Override public void onReceivedHttpError(WebView view, WebResourceRequest request, WebResourceResponse response) {
                if (request.isForMainFrame()) fail("HTTP " + response.getStatusCode());
            }

            @Override public void onPageFinished(WebView view, String url) {
                if (!url.equals(view.getUrl())) return;
                back.setEnabled(view.canGoBack());
                back.setAlpha(back.isEnabled() ? 1 : 0.4f);
                if (failed) return;
                title.setText(view.getTitle());
                view.postVisualStateCallback(0, new WebView.VisualStateCallback() {
                    @Override public void onComplete(long id) {
                        if (page == null || failed || !url.equals(page.getUrl())) return;
                        Log.i(TAG, "Ready " + url + " title=" + page.getTitle()
                                + " back=" + page.canGoBack() + " PID=" + Process.myPid()
                                + " UID=" + Process.myUid() + " accelerated=" + page.isHardwareAccelerated());
                    }
                });
            }
        });
        page.setOnScrollChangeListener(new View.OnScrollChangeListener() {
            @Override public void onScrollChange(View view, int x, int y, int oldX, int oldY) {
                if (oldY < 120 && y >= 120)
                    Log.i(TAG, "Scrolled " + page.getUrl() + " y=" + y);
            }
        });
        layout.addView(page, new LinearLayout.LayoutParams(-1, 0, 1));
        setContentView(layout);
        if (state == null || page.restoreState(state) == null) page.loadUrl(HOME);
    }

    private void fail(String message) {
        failed = true;
        title.setText(message);
        Log.e(TAG, "Failed " + message);
    }

    @Override protected void onSaveInstanceState(Bundle state) {
        super.onSaveInstanceState(state);
        page.saveState(state);
    }

    @Override public void onBackPressed() {
        if (page.canGoBack()) page.goBack();
        else super.onBackPressed();
    }

    @Override protected void onDestroy() {
        ((LinearLayout) page.getParent()).removeView(page);
        page.destroy();
        page = null;
        super.onDestroy();
    }
}

package com.saatuoi.desynckiller;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.webkit.JavascriptInterface;
import android.webkit.WebView;
import android.webkit.WebViewClient;

public class MainActivity extends Activity {
    private WebView web;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        web = new WebView(this);
        web.setBackgroundColor(0xff0e0e0e);
        web.getSettings().setJavaScriptEnabled(true);
        web.getSettings().setDomStorageEnabled(true);
        web.getSettings().setTextZoom(100);
        web.addJavascriptInterface(new Bridge(), "Android");
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView v, String url) { // links open in the browser; only the built-in page runs in here
                if (url.startsWith("https://")) try { startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(url))); } catch (Exception e) { }
                return true;
            }
        });
        setContentView(web);
        web.loadUrl("file:///android_asset/index.html");
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission("android.permission.POST_NOTIFICATIONS") != 0) requestPermissions(new String[] { "android.permission.POST_NOTIFICATIONS" }, 1);
        if (PingService.prefs(this).getBoolean("auto", true)) PingService.start(this);
    }

    @Override public void onRequestPermissionsResult(int code, String[] p, int[] r) { if (PingService.running) PingService.start(this); } // show the notification now that it's allowed
    @Override protected void onResume() { super.onResume(); web.onResume(); }
    @Override protected void onPause() { web.onPause(); super.onPause(); }
    @Override protected void onDestroy() { web.destroy(); super.onDestroy(); }
    @Override public void onBackPressed() { moveTaskToBack(true); } // back hides the app instead of closing it

    /** What the page can ask the app to do. */
    private final class Bridge {
        @JavascriptInterface public String state() {
            android.content.SharedPreferences p = PingService.prefs(MainActivity.this);
            return "{" + PingService.core.json() + ",\"running\":" + PingService.running + ",\"auto\":" + p.getBoolean("auto", true) + ",\"alerts\":" + p.getBoolean("alerts", false) + ",\"host\":\"" + p.getString("host", "1.1.1.1") + "\"}";
        }
        @JavascriptInterface public void start() { runOnUiThread(new Runnable() { public void run() { PingService.start(MainActivity.this); } }); }
        @JavascriptInterface public void stop() { stopService(new Intent(MainActivity.this, PingService.class)); }
        @JavascriptInterface public void set(String key, boolean on) { if (key.equals("auto") || key.equals("alerts")) PingService.prefs(MainActivity.this).edit().putBoolean(key, on).apply(); }
        @JavascriptInterface public boolean host(String h) {
            if (!h.matches("[A-Za-z0-9.:-]{1,253}")) return false;
            PingService.prefs(MainActivity.this).edit().putString("host", h).apply();
            return true;
        }
        @JavascriptInterface public void share() {
            final Intent i = new Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_SUBJECT, "Desync Killer ping report").putExtra(Intent.EXTRA_TEXT, PingService.core.report());
            runOnUiThread(new Runnable() { public void run() { startActivity(Intent.createChooser(i, "Share report")); } });
        }
    }
}

package com.saatuoi.desynckiller;

import android.app.Notification;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Build;
import android.os.IBinder;
import android.os.PowerManager;
import android.os.SystemClock;
import java.net.InetAddress;

/** Keeps measuring your ping while you're in other apps, and shows it in a notification. */
public class PingService extends Service {
    static final PingCore core = new PingCore();
    static volatile boolean running;
    static final String STOP = "stop", LIVE = "live", ALERT = "alert";
    private volatile Thread worker;
    private long lastAlert;

    static SharedPreferences prefs(Context c) { return c.getSharedPreferences("settings", MODE_PRIVATE); }

    static void start(Context c) {
        Intent i = new Intent(c, PingService.class);
        // startForegroundService exists from Android 8 (this is compiled against an older SDK, hence the reflection)
        if (Build.VERSION.SDK_INT >= 26) {
            try { Context.class.getMethod("startForegroundService", Intent.class).invoke(c, i); return; } catch (Exception e) { return; }
        }
        c.startService(i);
    }

    @Override public IBinder onBind(Intent i) { return null; }

    @Override public int onStartCommand(Intent i, int flags, int id) {
        if (i != null && STOP.equals(i.getAction())) { stopSelf(); return START_NOT_STICKY; }
        channel(LIVE, "Live ping", 2);
        channel(ALERT, "Lag spike alerts", 4);
        try { startForeground(1, live("Starting...")); } catch (RuntimeException e) { stopSelf(); return START_NOT_STICKY; } // Android can refuse a restart while the app is hidden
        if (worker == null) {
            running = true;
            worker = new Thread(new Runnable() { public void run() { loop(); } }, "ping");
            worker.start();
        }
        return START_STICKY;
    }

    @Override public void onDestroy() {
        running = false;
        Thread w = worker; worker = null;
        if (w != null) w.interrupt();
        stopForeground(true);
        super.onDestroy();
    }

    private void loop() {
        Thread me = Thread.currentThread();
        PowerManager pm = (PowerManager) getSystemService(POWER_SERVICE);
        String host = null; InetAddress addr = null; int n = 0; boolean paused = false;
        while (worker == me) {
            long t0 = SystemClock.elapsedRealtime();
            String want = prefs(this).getString("host", "1.1.1.1");
            if (!want.equals(host)) { host = want; addr = null; core.reset(host); }
            if (!pm.isInteractive()) { // nobody is playing with the screen off: save battery, and don't count sleep as lag
                if (!paused) { paused = true; show("Paused while the screen is off"); }
                if (!nap(2000)) return;
                continue;
            }
            paused = false;
            double ms = -1;
            try { if (addr == null) addr = InetAddress.getByName(host); ms = PingCore.ping(addr, 443); } catch (Exception e) { addr = null; }
            if (worker != me) return;
            long took = SystemClock.elapsedRealtime() - t0;
            if (pm.isInteractive() && took < 5000) {
                PingCore.Stats before = core.stats();
                core.add(ms);
                if (before.n >= 20 && (ms < 0 || ms > before.ping + PingCore.SPIKE)) alert(ms < 0 ? "A ping got no reply" : "Ping jumped to " + PingCore.r(ms) + " ms (usually " + PingCore.r(before.ping) + ")");
            }
            if (n++ % 2 == 0) {
                PingCore.Stats s = core.stats();
                show((s.last < 0 ? "No reply" : "Ping " + PingCore.r(s.last) + " ms") + "  |  jitter " + PingCore.r(s.jitter) + " ms  |  loss " + String.format(java.util.Locale.US, "%.1f", s.loss) + "%");
            }
            if (!nap(Math.max(100, 1000 - took))) return;
        }
    }

    private static boolean nap(long ms) { try { Thread.sleep(ms); return true; } catch (InterruptedException e) { return false; } }

    private void show(String text) {
        if (running) ((NotificationManager) getSystemService(NOTIFICATION_SERVICE)).notify(1, live(text));
    }

    private void alert(String text) {
        long now = SystemClock.elapsedRealtime();
        if (!prefs(this).getBoolean("alerts", false) || now - lastAlert < 30000) return; // at most one every 30 s
        lastAlert = now;
        ((NotificationManager) getSystemService(NOTIFICATION_SERVICE)).notify(2, builder(ALERT).setContentTitle("Lag spike").setContentText(text).setAutoCancel(true).setPriority(Notification.PRIORITY_HIGH).build());
    }

    private Notification live(String text) {
        PendingIntent stop = PendingIntent.getService(this, 1, new Intent(this, PingService.class).setAction(STOP), PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        return builder(LIVE).setContentTitle("Desync Killer is running").setContentText(text).setOngoing(true).setOnlyAlertOnce(true).setShowWhen(false)
            .addAction(new Notification.Action.Builder(null, "Stop", stop).build()).build();
    }

    private Notification.Builder builder(String channel) {
        Notification.Builder b = null;
        if (Build.VERSION.SDK_INT >= 26) {
            try { b = Notification.Builder.class.getConstructor(Context.class, String.class).newInstance(this, channel); } catch (Exception e) { }
        }
        if (b == null) b = new Notification.Builder(this);
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        return b.setSmallIcon(R.drawable.ic_stat).setColor(0xffff2d55).setContentIntent(open);
    }

    private void channel(String id, String name, int importance) { // notification channels exist from Android 8
        if (Build.VERSION.SDK_INT < 26) return;
        try {
            Class<?> c = Class.forName("android.app.NotificationChannel");
            Object ch = c.getConstructor(String.class, CharSequence.class, int.class).newInstance(id, name, importance);
            NotificationManager.class.getMethod("createNotificationChannel", c).invoke(getSystemService(NOTIFICATION_SERVICE), ch);
        } catch (Exception e) { }
    }
}

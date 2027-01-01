package com.saatuoi.desynckiller;

import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Date;
import java.util.List;
import java.util.Locale;

/** The ping measurements and their statistics. No Android code here, so it can be tested on a PC. */
final class PingCore {
    static final int TIMEOUT = 900, KEEP = 3600, WINDOW = 600; // ms, samples kept, samples in the stats
    static final double SPIKE = 80; // a lag spike is this many ms above the usual ping

    static final class Stats { int n, lost, spikes; double ping, worst, max, jitter, loss, last; }

    private final List<Double> v = new ArrayList<Double>(); // ms, or -1 for no reply
    private long total, started;
    private String host = "";

    synchronized void reset(String h) { v.clear(); total = 0; host = h; started = System.currentTimeMillis(); }

    synchronized void add(double ms) { v.add(ms); total++; if (v.size() > KEEP) v.remove(0); }

    /** Time to open a connection: one round trip, and it works on every phone without special rights. */
    static double ping(InetAddress a, int port) {
        Socket s = new Socket();
        long t0 = System.nanoTime();
        try { s.connect(new InetSocketAddress(a, port), TIMEOUT); return (System.nanoTime() - t0) / 1e6; }
        catch (java.net.ConnectException e) {
            // "refused" is still an answer from the server, so it still measures the trip; anything else is a loss
            String m = String.valueOf(e.getMessage()).toLowerCase(Locale.ROOT);
            return m.contains("refused") ? (System.nanoTime() - t0) / 1e6 : -1;
        }
        catch (Exception e) { return -1; }
        finally { try { s.close(); } catch (Exception e) { } }
    }

    static double median(List<Double> x) {
        if (x.isEmpty()) return 0;
        double[] a = new double[x.size()];
        for (int i = 0; i < a.length; i++) a[i] = x.get(i);
        Arrays.sort(a);
        return a[a.length / 2];
    }

    synchronized Stats stats() {
        Stats s = new Stats();
        List<Double> w = v.subList(Math.max(0, v.size() - WINDOW), v.size()), ok = new ArrayList<Double>();
        double prev = -1, js = 0; int jn = 0;
        for (double d : w) {
            s.n++;
            if (d < 0) { s.lost++; prev = -1; continue; }
            ok.add(d); s.max = Math.max(s.max, d);
            if (prev >= 0) { js += Math.abs(d - prev); jn++; }
            prev = d;
        }
        s.ping = median(ok);
        if (!ok.isEmpty()) {
            double[] a = new double[ok.size()];
            for (int i = 0; i < a.length; i++) a[i] = ok.get(i);
            Arrays.sort(a);
            s.worst = a[Math.min(a.length - 1, (int) (a.length * 0.95))];
        }
        for (double d : ok) if (d > s.ping + SPIKE) s.spikes++;
        s.jitter = jn > 0 ? js / jn : 0;
        s.loss = s.n > 0 ? 100.0 * s.lost / s.n : 0;
        s.last = v.isEmpty() ? 0 : v.get(v.size() - 1);
        return s;
    }

    static String verdict(Stats s) {
        if (s.n < 10) return "Collecting samples...";
        if (s.lost == s.n) return "No replies. Check your internet, or try another address.";
        if (s.loss >= 1) return "You're losing packets. That can cause rubber-banding. Try moving closer to the router or switching between Wi-Fi and mobile data.";
        if (s.spikes * 100.0 / s.n >= 1 || s.jitter > 15) return "Your ping is jumpy. Those jumps can feel like lag. Stop downloads and move closer to the router.";
        return "Your connection looks steady. If you still rubber-band, it's more likely the game's server or another player.";
    }

    static String r(double d) { return String.format(Locale.US, "%.0f", d); }

    /** Everything the page shows; the graph gets the last 120 samples. */
    synchronized String json() {
        Stats s = stats();
        StringBuilder b = new StringBuilder();
        b.append(String.format(Locale.US, "\"n\":%d,\"ping\":%.1f,\"worst\":%.1f,\"max\":%.1f,\"jitter\":%.1f,\"loss\":%.2f,\"spikes\":%d,\"last\":%.1f,\"total\":%d,", s.n, s.ping, s.worst, s.max, s.jitter, s.loss, s.spikes, s.last, total));
        b.append("\"verdict\":\"").append(verdict(s)).append("\",\"recent\":[");
        int from = Math.max(0, v.size() - 120);
        for (int i = from; i < v.size(); i++) { if (i > from) b.append(','); b.append(String.format(Locale.US, "%.1f", v.get(i))); }
        return b.append(']').toString();
    }

    synchronized String report() {
        Stats s = stats();
        SimpleDateFormat f = new SimpleDateFormat("yyyy-MM-dd HH:mm:ss", Locale.US);
        StringBuilder b = new StringBuilder("Desync Killer for Android 1.1 - ping report\n");
        b.append("Server:  ").append(host).append("\nStarted: ").append(f.format(new Date(started))).append("\nSaved:   ").append(f.format(new Date()));
        b.append("\n\nStats over the last ").append(s.n).append(" pings\nping ").append(r(s.ping)).append(" ms (worst 5%: ").append(r(s.worst)).append(", max ").append(r(s.max));
        b.append(")\njitter ").append(r(s.jitter)).append(" ms\nloss ").append(String.format(Locale.US, "%.1f", s.loss)).append("%\nlag spikes ").append(s.spikes);
        b.append("\n\n").append(verdict(s)).append("\n\nSamples, about one a second while the screen is on (ms, \"lost\" = no reply):\n");
        for (int i = Math.max(0, v.size() - WINDOW); i < v.size(); i++) b.append(v.get(i) < 0 ? "lost" : r(v.get(i))).append('\n');
        return b.toString();
    }
}

package org.sonicroute.android;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.os.Handler;
import org.sonicroute.android.platform.AndroidSystemPlatform;

/** Lifetime of one ADB helper. Its owner is fixed even when the transport remains connected. */
public final class ForegroundUser {
    private static final String SWITCHED = "android.intent.action.USER_SWITCHED";
    private static volatile int expected = -1;

    public static synchronized int bind() {
        if (expected < 0) {
            String requested = System.getenv("SONICROUTE_ANDROID_USER");
            expected = requested == null ? read() : Integer.parseInt(requested);
            if (expected < 0 || expected > 21474) throw new IllegalArgumentException("Invalid Android user");
        }
        requireCurrent();
        return expected;
    }

    private static int read() {
        try { return AndroidSystemPlatform.getCurrentUserId(); }
        catch (ReflectiveOperationException ex) { throw new IllegalStateException("Android user unavailable", ex); }
    }

    public static void requireCurrent() {
        if (expected < 0 || expected != read()) throw new IllegalStateException("Android user changed");
    }

    public static boolean stillCurrent() {
        try { requireCurrent(); return true; }
        catch (RuntimeException ex) { return false; }
    }

    public static void watch(Context context, Handler handler) {
        bind();
        // USER_SWITCHED is a protected system broadcast. Register before the second read to
        // catch switches during startup. The process owns only this helper's sockets/objects.
        context.registerReceiver(new BroadcastReceiver() {
            @Override public void onReceive(Context ignored, Intent event) {
                if (!SWITCHED.equals(event.getAction())) return;
                if (event.getIntExtra("android.intent.extra.user_handle", -1) != expected) System.exit(1);
            }
        }, new IntentFilter(SWITCHED), null, handler);
        requireCurrent();
    }

    private ForegroundUser() {}
}

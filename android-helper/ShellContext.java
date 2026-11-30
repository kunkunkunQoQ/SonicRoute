package org.sonicroute.android;

import android.content.AttributionSource;
import android.content.ContentResolver;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.IContentProvider;
import android.os.Process;
import java.lang.reflect.Field;

/**
 * Shell-attributed ContextWrapper for app_process helpers running under UID 2000 (com.android.shell).
 */
public final class ShellContext extends ContextWrapper {
    public static final String PACKAGE_NAME = "com.android.shell";
    private static volatile ShellContext instance;
    private static ShellContext scoped;

    public static synchronized ShellContext forForegroundUser() {
        int user = ForegroundUser.bind();
        if (user == 0) return get();
        if (scoped == null) {
            try {
                Context base = (Context) Context.class.getMethod("createContextAsUser", android.os.UserHandle.class, int.class)
                    .invoke(get().getBaseContext(), android.os.UserHandle.getUserHandleForUid(user * 100000), 0);
                scoped = new ShellContext(base);
            } catch (ReflectiveOperationException ex) { throw new IllegalStateException("Android user context unavailable", ex); }
        }
        return scoped;
    }

    private final ContentResolver contentResolver = new ContentResolver(this) {
        @SuppressWarnings("unused")
        protected IContentProvider acquireProvider(Context c, String name) {
            return AndroidWorkarounds.acquireExternalContentProvider(name);
        }

        @SuppressWarnings("unused")
        public boolean releaseProvider(IContentProvider icp) {
            return false;
        }

        @SuppressWarnings("unused")
        protected IContentProvider acquireUnstableProvider(Context c, String name) {
            return null;
        }

        @SuppressWarnings("unused")
        public boolean releaseUnstableProvider(IContentProvider icp) {
            return false;
        }

        @SuppressWarnings("unused")
        public void unstableProviderDied(IContentProvider icp) {
        }
    };

    private ShellContext(Context base) {
        super(base);
    }

    public static ShellContext get() {
        ShellContext current = instance;
        if (current == null) {
            // Resolve ActivityThread before taking the context lock; apply() calls us under its lock.
            Context systemContext = AndroidWorkarounds.getSystemContext();
            if (systemContext == null) {
                throw new IllegalStateException("System context unavailable in app_process");
            }
            synchronized (ShellContext.class) {
                current = instance;
                if (current == null) {
                    current = new ShellContext(systemContext);
                    instance = current;
                }
            }
        }
        return current;
    }

    @Override
    public String getPackageName() {
        return PACKAGE_NAME;
    }

    @Override
    public String getOpPackageName() {
        return PACKAGE_NAME;
    }

    @Override
    public AttributionSource getAttributionSource() {
        // The framework invokes this only where AttributionSource is available.
        return new AttributionSource.Builder(Process.myUid())
            .setPackageName(PACKAGE_NAME)
            .build();
    }

    @Override
    public int getDeviceId() {
        return 0;
    }

    @Override
    public Context getApplicationContext() {
        return this;
    }

    @Override
    public Context createPackageContext(String packageName, int flags) {
        return this;
    }

    @Override
    public Context createAttributionContext(String attributionTag) {
        return this;
    }

    @Override
    public Context createDeviceContext(int deviceId) {
        return this;
    }

    @Override
    public ContentResolver getContentResolver() {
        return contentResolver;
    }

    @Override
    public Object getSystemService(String name) {
        Object service = super.getSystemService(name);
        if (service == null) {
            return null;
        }
        if (Context.CLIPBOARD_SERVICE.equals(name)
            || "semclipboard".equals(name)
            || Context.ACTIVITY_SERVICE.equals(name)) {
            bindServiceContext(service, name);
        }
        return service;
    }

    private void bindServiceContext(Object service, String name) {
        Class<?> type = service.getClass();
        while (type != null) {
            try {
                Field field = type.getDeclaredField("mContext");
                field.setAccessible(true);
                field.set(service, this);
                return;
            } catch (NoSuchFieldException ignored) {
                type = type.getSuperclass();
            } catch (IllegalAccessException | RuntimeException error) {
                System.err.println("ShellContext: could not bind mContext on " + name + ": " + error);
                return;
            }
        }
    }
}

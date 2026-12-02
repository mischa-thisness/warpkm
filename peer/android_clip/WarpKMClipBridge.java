import android.content.ClipData;
import android.content.IOnPrimaryClipChangedListener;
import android.os.IBinder;
import android.os.Looper;
import android.os.RemoteException;
import android.util.Base64;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;

/**
 * WarpKMClipBridge — lightweight Android 10-17+ background clipboard daemon
 * running via app_process64 as UID 2000 (com.android.shell, which holds
 * READ_CLIPBOARD_IN_BACKGROUND and SET_CLIP_SOURCE natively with zero root).
 *
 * Line protocol (UTF-8, single-line Base64 payloads):
 *   stdin  -> "SET <base64>\n" | "GET\n" | "PING\n" | "QUIT\n"
 *   stdout <- "READY\n" | "CLIP <base64>\n" | "OK\n" | "VAL <base64>\n" | "PONG\n" | "ERR <msg>\n"
 */
public final class WarpKMClipBridge {
    private static final String CALLING_PKG = "com.android.shell";
    private static final int MAX_TEXT_BYTES = 4 * 1024 * 1024;
    private static final Object OUT_LOCK = new Object();
    private static final Object STATE_LOCK = new Object();

    private static Object sClipboard;
    private static Method sGetPrimaryClip;
    private static Method sSetPrimaryClip;
    private static Method sAddListener;

    private static String sLastSetText = null;
    private static long sLastSetAtMs = 0L;
    private static String sLastEmittedText = null;
    private static long sLastEmittedAtMs = 0L;

    private static void emit(String line) {
        synchronized (OUT_LOCK) {
            System.out.println(line);
            System.out.flush();
        }
    }

    private static void initClipboard() throws Exception {
        Class<?> sm = Class.forName("android.os.ServiceManager");
        Method getSvc = sm.getDeclaredMethod("getService", String.class);
        IBinder binder = (IBinder) getSvc.invoke(null, "clipboard");
        if (binder == null) {
            throw new IllegalStateException("clipboard service binder is null");
        }
        Class<?> stub = Class.forName("android.content.IClipboard$Stub");
        sClipboard = stub.getDeclaredMethod("asInterface", IBinder.class).invoke(null, binder);
        for (Method m : sClipboard.getClass().getMethods()) {
            String name = m.getName();
            if ("getPrimaryClip".equals(name)) {
                sGetPrimaryClip = m;
            } else if ("setPrimaryClip".equals(name)) {
                sSetPrimaryClip = m;
            } else if ("addPrimaryClipChangedListener".equals(name)) {
                sAddListener = m;
            }
        }
        if (sGetPrimaryClip == null || sSetPrimaryClip == null) {
            throw new IllegalStateException("IClipboard get/set methods not found");
        }
    }

    /**
     * Dynamically adapts to Android 10-17+ IClipboard signatures:
     *   2 args: (pkg, userId)
     *   3 args: (pkg, attrTag, userId)
     *   4 args: (pkg, attrTag, userId, deviceId)
     *   plus leading ClipData or IOnPrimaryClipChangedListener prefix arg.
     */
    private static Object invokeClipboard(Method m, Object... prefix) throws Exception {
        Class<?>[] p = m.getParameterTypes();
        Object[] args = new Object[p.length];
        for (int i = 0; i < prefix.length && i < p.length; i++) {
            args[i] = prefix[i];
        }
        int idx = prefix.length;
        int strCount = 0;
        while (idx < p.length) {
            Class<?> t = p[idx];
            if (t == String.class) {
                args[idx] = (strCount == 0) ? CALLING_PKG : null;
                strCount++;
            } else if (t == int.class) {
                args[idx] = 0; // userId=0 / deviceId=0
            } else if (t == boolean.class) {
                args[idx] = false;
            } else {
                args[idx] = null;
            }
            idx++;
        }
        return m.invoke(sClipboard, args);
    }

    private static String getClipboardText() throws Exception {
        ClipData cd = (ClipData) invokeClipboard(sGetPrimaryClip);
        if (cd == null || cd.getItemCount() == 0) {
            return "";
        }
        ClipData.Item item = cd.getItemAt(0);
        if (item == null) {
            return "";
        }
        CharSequence cs = item.getText();
        if (cs != null && cs.length() > 0) {
            return cs.toString();
        }
        String html = item.getHtmlText();
        if (html != null && !html.isEmpty()) {
            return html;
        }
        if (item.getUri() != null) {
            return item.getUri().toString();
        }
        return "";
    }

    private static void setClipboardText(String text) throws Exception {
        synchronized (STATE_LOCK) {
            sLastSetText = text;
            sLastSetAtMs = System.currentTimeMillis();
        }
        ClipData cd = ClipData.newPlainText("WarpKM", text);
        invokeClipboard(sSetPrimaryClip, cd);
    }

    private static void onClipChanged() {
        try {
            String text = getClipboardText();
            if (text == null || text.isEmpty()) {
                return;
            }
            long now = System.currentTimeMillis();
            synchronized (STATE_LOCK) {
                if (text.equals(sLastSetText) && (now - sLastSetAtMs) < 2000L) {
                    return;
                }
                if (text.equals(sLastEmittedText) && (now - sLastEmittedAtMs) < 400L) {
                    return;
                }
                sLastEmittedText = text;
                sLastEmittedAtMs = now;
            }
            byte[] utf8 = text.getBytes(StandardCharsets.UTF_8);
            if (utf8.length == 0 || utf8.length > MAX_TEXT_BYTES) {
                return;
            }
            String b64 = Base64.encodeToString(utf8, Base64.NO_WRAP);
            emit("CLIP " + b64);
        } catch (Throwable t) {
            emit("ERR listener:" + t.getClass().getSimpleName());
        }
    }

    public static void main(String[] args) {
        try {
            Looper.prepareMainLooper();
            initClipboard();

            if (sAddListener != null) {
                IOnPrimaryClipChangedListener listener = new IOnPrimaryClipChangedListener.Stub() {
                    @Override
                    public void dispatchPrimaryClipChanged() throws RemoteException {
                        onClipChanged();
                    }
                };
                invokeClipboard(sAddListener, listener);
            }

            Thread stdinThread = new Thread(() -> {
                try (BufferedReader br = new BufferedReader(new InputStreamReader(System.in, StandardCharsets.UTF_8))) {
                    String line;
                    while ((line = br.readLine()) != null) {
                        if (line.equals("PING")) {
                            emit("PONG");
                        } else if (line.equals("QUIT")) {
                            System.exit(0);
                        } else if (line.equals("GET")) {
                            try {
                                String cur = getClipboardText();
                                byte[] utf8 = cur.getBytes(StandardCharsets.UTF_8);
                                String b64 = Base64.encodeToString(utf8, Base64.NO_WRAP);
                                emit("VAL " + b64);
                            } catch (Throwable t) {
                                emit("ERR get:" + t.getClass().getSimpleName());
                            }
                        } else if (line.startsWith("SET ")) {
                            try {
                                String b64 = line.substring(4).trim();
                                byte[] raw = Base64.decode(b64, Base64.DEFAULT);
                                String text = new String(raw, StandardCharsets.UTF_8);
                                setClipboardText(text);
                                emit("OK");
                            } catch (Throwable t) {
                                emit("ERR set:" + t.getClass().getSimpleName());
                            }
                        }
                    }
                } catch (Throwable ignored) {
                }
                System.exit(0);
            }, "WarpKM-ClipStdin");
            stdinThread.setDaemon(true);
            stdinThread.start();

            emit("READY");
            Looper.loop();
        } catch (Throwable t) {
            emit("ERR fatal:" + t.getMessage());
            System.exit(1);
        }
    }
}

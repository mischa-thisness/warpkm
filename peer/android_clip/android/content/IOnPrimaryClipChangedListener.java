package android.content;

import android.os.Binder;
import android.os.IBinder;
import android.os.IInterface;
import android.os.RemoteException;

/**
 * Compile-time stub only (excluded from classes.dex; supplied at runtime by Android framework.jar).
 */
public interface IOnPrimaryClipChangedListener extends IInterface {
    void dispatchPrimaryClipChanged() throws RemoteException;

    abstract class Stub extends Binder implements IOnPrimaryClipChangedListener {
        public Stub() {}

        @Override
        public IBinder asBinder() {
            return this;
        }
    }
}

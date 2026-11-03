package com.clipboard.clip.platform.enhanced;
import android.os.ParcelFileDescriptor;
import com.clipboard.clip.platform.enhanced.ICaptureEvents;
interface ICaptureBridge {
    void subscribe(ICaptureEvents callback) = 0;
    void unsubscribe() = 1;
    boolean healthy() = 2;
    ParcelFileDescriptor openText(long snapshotId) = 3;
    void destroy() = 16777114;
}

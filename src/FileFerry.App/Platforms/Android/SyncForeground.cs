using Android.App;
using Android.Content;
using FileFerry.App.Resources;

namespace FileFerry.App;

/// <summary>
/// Notification of the active run for the <c>dataSync</c> FGS (the service lives only for
/// the duration of the transfer). Channel at <see cref="NotificationImportance.Low"/> — no sound,
/// no banner; the text carries only the pair's display-name (secrets cannot be here).
/// Notification ids are claimed per transferring pair from a slot table over
/// <see cref="NotificationIdBase"/>: WorkManager cancels a finished worker's notification by its
/// id, so a shared id would let the first pair home strip the indicator off the pair whose bytes
/// are still moving - each pair now owns exactly the id its own worker posted, and only the
/// release of that claim cancels it.
/// </summary>
internal static class SyncForeground
{
    /// <summary>
    /// First id of the block; a claimed slot adds one. The base itself only survives as the
    /// fallback when the table is full (more simultaneous transfers than slots — pathological).
    /// </summary>
    internal const int NotificationIdBase = 4711;

    /// <summary>
    /// Simultaneous transfers the slot table covers before pairs would have to share an id.
    /// </summary>
    private const int SlotCapacity = 32;

    private const string ChannelId = "fileferry.sync";

    private static readonly Dictionary<Guid, int> Slots = [];
    private static readonly object OwnerGate = new();

    /// <summary>The table mark of a pair that shares the base id; releasing the last of them cancels it.</summary>
    private const int OverflowSlot = -1;

    private static int OverflowHolders;

    /// <summary>
    /// <c>ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC</c> (0x1, API 29). The constant is marked
    /// obsolete in Mono.Android (the type was removed from the enum in the SDK 36 reference), but
    /// the Android 17 runtime still accepts it for apps holding the FOREGROUND_SERVICE_DATA_SYNC
    /// permission; we keep our own field as a plain number to stay independent of the volatile SDK
    /// API surface.
    /// </summary>
    private const int FgsTypeDataSync = 0x1;

    /// <summary>
    /// Claim this pair's notification id before posting: taken from the table, kept until the
    /// worker's release (refusal or finish). Idempotent per pair inside one claim cycle.
    /// </summary>
    internal static int ClaimNotificationId(Guid pairId)
    {
        lock (OwnerGate)
        {
            if (Slots.TryGetValue(pairId, out var claimed))
            {
                return claimed == OverflowSlot ? NotificationIdBase : NotificationIdBase + claimed + 1;
            }

            for (var slot = 0; slot < SlotCapacity; slot++)
            {
                if (!Slots.ContainsValue(slot))
                {
                    Slots[pairId] = slot;
                    return NotificationIdBase + slot + 1;
                }
            }

            // more live transfers than slots: sharing the legacy id is the honest degradation -
            // the claim is still recorded, so the last of the overflow holders dismisses it
            Slots[pairId] = OverflowSlot;
            OverflowHolders++;
            return NotificationIdBase;
        }
    }

    /// <summary>
    /// Info for <c>SetForegroundAsync</c>: the channel is created lazily on the first run;
    /// the id comes from the pair's claim, never from a shared constant.
    /// </summary>
    /// <param name="pairName">Pair display-name from the input data (empty — generic text).</param>
    /// <param name="notificationId">The id claimed for this pair by <see cref="ClaimNotificationId"/>.</param>
    internal static AndroidX.Work.ForegroundInfo Info(Context context, string? pairName, int notificationId)
    {
        EnsureChannel(context);
        var notification = new Notification.Builder(context, ChannelId)
            .SetContentTitle(AppStrings.SyncForegroundTitle)
            .SetContentText(string.IsNullOrWhiteSpace(pairName) ? AppStrings.SyncForegroundDefaultBody : pairName)
            .SetSmallIcon(Resource.Drawable.fileferry_stat_sync)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetCategory(Notification.CategoryProgress)
            .SetShowWhen(false)
            .Build();
        // Explicit FGS type: the parameterless WorkManager 2.12 constructor sets
        // foregroundServiceType=0 ("none"), and on Android 14+ (SDK 37) startForeground
        // then dies with InvalidForegroundServiceTypeException — a process crash on "Sync now".
        // The value must be a subset of the manifest type (dataSync).
        return new AndroidX.Work.ForegroundInfo(notificationId, notification, FgsTypeDataSync);
    }

    /// <summary>
    /// Free the pair's slot and cancel its own notification (best-effort: the platform may have
    /// already taken it down when the worker stopped). A pair that never claimed cancels nothing -
    /// there is no shared id to protect anymore.
    /// </summary>
    internal static void ReleaseAndDismiss(Context context, Guid pairId)
    {
        int slot;
        lock (OwnerGate)
        {
            if (!Slots.Remove(pairId, out slot))
            {
                return;
            }

            if (slot == OverflowSlot)
            {
                OverflowHolders--;
                if (OverflowHolders > 0)
                {
                    // the shared notification still speaks for other transfers that overflowed
                    return;
                }
            }
        }

        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.Cancel(NotificationIdBase + slot + 1);
    }

    /// <summary>
    /// Creates the Low-importance channel (idempotent; the provider respects user overrides).
    /// </summary>
    private static void EnsureChannel(Context context)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        if (manager.GetNotificationChannel(ChannelId) is null)
        {
            manager.CreateNotificationChannel(
                new NotificationChannel(ChannelId, AppStrings.SyncChannelName, NotificationImportance.Low));
        }
    }
}

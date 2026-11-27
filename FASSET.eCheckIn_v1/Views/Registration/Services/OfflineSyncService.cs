using System;
using System.Linq;
using System.Threading;
using System.Web.Hosting;
using FASSET.eCheckIn_v1.Data_Access_Layer;
using FASSET.eCheckIn_v1.Models;

namespace FASSET.eCheckIn_v1.Services
{
    public class SyncResult
    {
        public int Synced { get; set; }
        public int AlreadyThere { get; set; }
        public int Failed { get; set; }
        public bool StillOffline { get; set; }
        public bool Skipped { get; set; }
        public int PendingAfter { get; set; }

        // Set when syncing is blocked by a setup problem (not by any one check-in).
        public string Message { get; set; }

        // Event registrations made while the database was down.
        public int EventsSynced { get; set; }
        public int EventsAlreadyThere { get; set; }
        public int EventsFailed { get; set; }
        public int EventsPendingAfter { get; set; }
    }

    // Drains the offline queues: check-ins into mst_dailyCheckIn_tbl, then
    // event registrations into dbo.EventRegistrations. Triggered three ways:
    //   1. right after any successful live check-in (proof the DB is back),
    //   2. a self-stopping timer that starts when something is queued,
    //   3. the "Sync now" button on the Settings page.
    // Only one sync runs at a time.
    public static class OfflineSyncService
    {
        private static readonly object SyncLock = new object();
        private static readonly object TimerLock = new object();
        private static System.Threading.Timer _timer;

        public static SyncResult SyncPending()
        {
            var result = new SyncResult();

            if (!Monitor.TryEnter(SyncLock))
            {
                result.Skipped = true;
                result.PendingAfter = OfflineCheckInQueue.PendingCount();
                result.EventsPendingAfter = OfflineEventQueue.PendingCount();
                return result;
            }

            try
            {
                var db = new dal();

                foreach (string path in OfflineCheckInQueue.GetPendingFiles())
                {
                    OfflineCheckIn item;
                    if (!OfflineCheckInQueue.TryRead(path, out item))
                    {
                        OfflineCheckInQueue.MarkUnreadableFailed(path);
                        result.Failed++;
                        continue;
                    }

                    try
                    {
                        bool alreadyExisted;
                        int code = db.ReplayOfflineCheckIn(item, out alreadyExisted);
                        OfflineCheckInQueue.CloseCircuit();

                        if (code == 99)
                        {
                            OfflineCheckInQueue.MarkProcessed(path, item, "Written to the database with its original check-in time.");
                            result.Synced++;
                        }
                        else if (code == 0)
                        {
                            OfflineCheckInQueue.MarkProcessed(path, item, alreadyExisted
                                ? "A check-in already existed for this employee on that day - nothing to write."
                                : "The stored procedure reported this employee had already checked in on that day - nothing to write.");
                            result.AlreadyThere++;
                        }
                        else
                        {
                            Quarantine(db, path, item, "Stored procedure returned " + code + " (" + Describe(code) + ").");
                            result.Failed++;
                        }
                    }
                    catch (OfflineSyncSetupException ex)
                    {
                        // Setup problem, not a problem with this item: leave everything queued.
                        OfflineCheckInQueue.RecordAttempt(path, item, ex.Message);
                        result.Message = ex.Message;
                        break;
                    }
                    catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                    {
                        // Still down: leave this and everything behind it queued.
                        OfflineCheckInQueue.RecordAttempt(path, item, ex.Message);
                        result.StillOffline = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        // Anything else is a problem with this one item - park it so it can't block the rest.
                        Quarantine(db, path, item, "Unexpected error: " + ex.Message);
                        result.Failed++;
                    }
                }

                OfflineCheckInQueue.PurgeProcessed(30);

                // Event registrations - only if the database answered above
                // (no point trying again if check-ins just found it down).
                if (!result.StillOffline)
                    SyncPendingEvents(db, result);
                OfflineEventQueue.PurgeProcessed(30);
            }
            finally
            {
                Monitor.Exit(SyncLock);
            }

            result.PendingAfter = OfflineCheckInQueue.PendingCount();
            result.EventsPendingAfter = OfflineEventQueue.PendingCount();
            return result;
        }

        // Writes queued event registrations with their original time. A
        // second registration with the same email for the same event (e.g.
        // one queued offline, one made after the database came back) is
        // skipped and noted, not written twice.
        private static void SyncPendingEvents(dal db, SyncResult result)
        {
            var events = new EventsDal();
            foreach (string path in OfflineEventQueue.GetPendingFiles())
            {
                OfflineEventRegistration item;
                if (!OfflineEventQueue.TryRead(path, out item))
                {
                    OfflineEventQueue.MarkUnreadableFailed(path);
                    result.EventsFailed++;
                    continue;
                }

                try
                {
                    if (!events.EventExists(item.EventId))
                    {
                        QuarantineEvent(db, path, item, "The event no longer exists in the database.");
                        result.EventsFailed++;
                        continue;
                    }

                    // Only answers to fields that still exist (a field removed
                    // with no answers yet is deleted outright).
                    var fieldIds = events.GetAllFieldIds(item.EventId);
                    var values = item.GetValuesByFieldId()
                        .Where(v => fieldIds.Contains(v.Key))
                        .ToDictionary(v => v.Key, v => v.Value);

                    var saved = events.SaveRegistration(item.EventId, values, item.DedupeKey, item.ConsentGiven, item.IpAddress,
                        item.GetSubmittedAt(), item.Latitude, item.Longitude, item.LocationAccuracy);
                    OfflineCheckInQueue.CloseCircuit();

                    if (saved == EventSubmitResult.Saved)
                    {
                        OfflineEventQueue.MarkProcessed(path, item, "Written to the database with its original time.");
                        result.EventsSynced++;
                    }
                    else
                    {
                        OfflineEventQueue.MarkProcessed(path, item, "Skipped: " + item.DedupeKey + " was already registered for this event.");
                        result.EventsAlreadyThere++;
                    }
                }
                catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                {
                    OfflineEventQueue.RecordAttempt(path, item, ex.Message);
                    result.StillOffline = true;
                    break;
                }
                catch (Exception ex)
                {
                    QuarantineEvent(db, path, item, "Unexpected error: " + ex.Message);
                    result.EventsFailed++;
                }
            }
        }

        private static void QuarantineEvent(dal db, string path, OfflineEventRegistration item, string reason)
        {
            OfflineEventQueue.MarkFailed(path, item, reason);
            try
            {
                db.LogApplicationError(
                    "Offline event registration could not be replayed: " + reason + " [event " + item.EventId + " '" + item.EventTitle
                    + "', submitted " + item.SubmittedAtSast + ", queue id " + item.QueueId + "]",
                    null,
                    "Offline event sync");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineSyncService: could not log quarantined event registration: " + ex.Message);
            }
        }

        private static bool AnyPending()
        {
            return OfflineCheckInQueue.HasPending() || OfflineEventQueue.HasPending();
        }

        private static void Quarantine(dal db, string path, OfflineCheckIn item, string reason)
        {
            OfflineCheckInQueue.MarkFailed(path, item, reason);
            try
            {
                db.LogApplicationError(
                    "Offline check-in could not be replayed: " + reason + " [employee: " + item.Employee +
                    ", checked in " + item.CheckInTimeSast + ", queue id " + item.QueueId + "]",
                    null,
                    item.Employee);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineSyncService: could not log quarantined item: " + ex.Message);
            }
        }

        // Codes as actually returned by mst_spCheckInEmployee.
        private static string Describe(int code)
        {
            switch (code)
            {
                case -1: return "department does not exist";
                case -2: return "user does not exist";
                case -3: return "the check-in insert failed - see ErrorLog";
                default: return "unexpected code";
            }
        }

        // Cheap file check only - safe to call from Application_Start.
        public static void EnsureRunning()
        {
            try
            {
                if (!AnyPending()) { return; }
                lock (TimerLock)
                {
                    if (_timer == null)
                    {
                        _timer = new System.Threading.Timer(OnTimer, null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineSyncService.EnsureRunning failed: " + ex);
            }
        }

        private static void OnTimer(object state)
        {
            // An unhandled exception on a timer thread would take down the worker process.
            try
            {
                SyncPending();
                if (!AnyPending()) { StopTimer(); }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineSyncService timer tick failed: " + ex);
            }
        }

        private static void StopTimer()
        {
            lock (TimerLock)
            {
                if (_timer != null)
                {
                    _timer.Dispose();
                    _timer = null;
                }
            }
        }

        // Called after a successful live check-in or event registration: the
        // DB just worked, so drain the queues.
        public static void TriggerIfPending()
        {
            try
            {
                if (!AnyPending()) { return; }
                HostingEnvironment.QueueBackgroundWorkItem(ct => { SyncPending(); });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineSyncService.TriggerIfPending failed: " + ex);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Hosting;
using System.Web.Script.Serialization;
using FASSET.eCheckIn_v1.Models;

namespace FASSET.eCheckIn_v1.Services
{
    // One event registration that could not be written to the database when
    // it was submitted. Saved as a JSON file and replayed into
    // dbo.EventRegistrations / dbo.EventResponses once the database is back,
    // with its original submission time.
    // Times are ISO strings, not DateTime, for the same reason as
    // OfflineCheckIn (JavaScriptSerializer shifts DateTime to UTC).
    public class OfflineEventRegistration
    {
        public OfflineEventRegistration()
        {
            Values = new Dictionary<string, string>();
        }

        public string QueueId { get; set; }
        public int EventId { get; set; }
        public string EventTitle { get; set; }

        // Field id (as text - JSON keys must be strings) -> cleaned answer.
        public Dictionary<string, string> Values { get; set; }
        public string DedupeKey { get; set; }
        public bool ConsentGiven { get; set; }
        public string IpAddress { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? LocationAccuracy { get; set; }

        public string SubmittedAtSast { get; set; }
        public string QueuedAtSast { get; set; }
        public int Attempts { get; set; }
        public string LastError { get; set; }
        public string LastAttemptSast { get; set; }
        public string ResolvedAtSast { get; set; }
        public string ResolutionNote { get; set; }

        public DateTime GetSubmittedAt()
        {
            return DateTime.ParseExact(SubmittedAtSast, OfflineCheckIn.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);
        }

        public Dictionary<int, string> GetValuesByFieldId()
        {
            var result = new Dictionary<int, string>();
            foreach (var pair in Values ?? new Dictionary<string, string>())
            {
                int id;
                if (int.TryParse(pair.Key, out id)) result[id] = pair.Value;
            }
            return result;
        }
    }

    // File queue for event registrations, next to the check-in queue:
    //   <root>\pending\    waiting to be written
    //   <root>\processed\  written, or skipped as a duplicate (kept 30 days)
    //   <root>\failed\     couldn't be written - needs a person (also in ErrorLog)
    //   <root>\cache\      last known copy of the active events and their forms
    // Uses the check-in queue's circuit breaker and connectivity rules, so
    // both features agree on whether the database is down.
    public static class OfflineEventQueue
    {
        private static readonly object FileLock = new object();

        public static string RootFolder
        {
            get
            {
                string configured = ConfigurationManager.AppSettings["OfflineEventFolder"];
                if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
                string mapped = HostingEnvironment.MapPath("~/App_Data/OfflineEventRegistrations");
                return mapped ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "OfflineEventRegistrations");
            }
        }

        private static string PendingFolder { get { return Path.Combine(RootFolder, "pending"); } }
        private static string ProcessedFolder { get { return Path.Combine(RootFolder, "processed"); } }
        private static string FailedFolder { get { return Path.Combine(RootFolder, "failed"); } }
        public static string CacheFolder { get { return Path.Combine(RootFolder, "cache"); } }

        // ---------------- queue ----------------

        // False if it could NOT be saved to disk - the caller must then tell
        // the person it wasn't recorded.
        public static bool TryEnqueue(OfflineEventRegistration item, string error)
        {
            try
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(PendingFolder);
                    item.QueueId = Guid.NewGuid().ToString("N");
                    item.QueuedAtSast = OfflineCheckIn.Format(OfflineCheckInQueue.SastNow());
                    item.Attempts = 0;
                    item.LastError = error;

                    string fileName = item.GetSubmittedAt().ToString("yyyyMMddHHmmssfff") + "_e" + item.EventId + "_" + item.QueueId.Substring(0, 8) + ".json";
                    string finalPath = Path.Combine(PendingFolder, fileName);
                    File.WriteAllText(finalPath + ".tmp", Serialize(item));
                    File.Move(finalPath + ".tmp", finalPath);
                }
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineEventQueue.TryEnqueue failed: " + ex);
                return false;
            }
        }

        public static string[] GetPendingFiles()
        {
            if (!Directory.Exists(PendingFolder)) return new string[0];
            string[] files = Directory.GetFiles(PendingFolder, "*.json");
            Array.Sort(files, StringComparer.Ordinal);
            return files;
        }

        public static bool HasPending() { return GetPendingFiles().Length > 0; }
        public static int PendingCount() { return GetPendingFiles().Length; }

        public static int FailedCount()
        {
            return Directory.Exists(FailedFolder) ? Directory.GetFiles(FailedFolder, "*.json").Length : 0;
        }

        // Queued registrations for one event (for the Responses page).
        public static int PendingCountForEvent(int eventId)
        {
            return GetPendingFiles().Count(f => Path.GetFileName(f).Contains("_e" + eventId + "_"));
        }

        // Is this email already waiting in the queue for this event? Lets the
        // form refuse a second registration even while offline.
        public static bool IsQueuedDuplicate(int eventId, string dedupeKey)
        {
            if (string.IsNullOrEmpty(dedupeKey)) return false;
            foreach (var path in GetPendingFiles().Where(f => Path.GetFileName(f).Contains("_e" + eventId + "_")))
            {
                OfflineEventRegistration item;
                if (TryRead(path, out item) && item.EventId == eventId && item.DedupeKey == dedupeKey) return true;
            }
            return false;
        }

        public static bool TryRead(string path, out OfflineEventRegistration item)
        {
            try
            {
                item = new JavaScriptSerializer().Deserialize<OfflineEventRegistration>(File.ReadAllText(path));
                return item != null && item.EventId > 0 && !string.IsNullOrEmpty(item.SubmittedAtSast);
            }
            catch (Exception)
            {
                item = null;
                return false;
            }
        }

        public static void RecordAttempt(string path, OfflineEventRegistration item, string error)
        {
            try
            {
                item.Attempts++;
                item.LastError = error;
                item.LastAttemptSast = OfflineCheckIn.Format(OfflineCheckInQueue.SastNow());
                lock (FileLock)
                {
                    File.WriteAllText(path + ".tmp", Serialize(item));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(path + ".tmp", path);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineEventQueue.RecordAttempt failed: " + ex);
            }
        }

        public static void MarkProcessed(string path, OfflineEventRegistration item, string note) { MoveResolved(ProcessedFolder, path, item, note); }
        public static void MarkFailed(string path, OfflineEventRegistration item, string note) { MoveResolved(FailedFolder, path, item, note); }

        public static void MarkUnreadableFailed(string path)
        {
            try
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(FailedFolder);
                    string dest = Path.Combine(FailedFolder, Path.GetFileName(path) + ".unreadable");
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(path, dest);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineEventQueue.MarkUnreadableFailed failed: " + ex);
            }
        }

        private static void MoveResolved(string folder, string path, OfflineEventRegistration item, string note)
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(folder);
                item.ResolvedAtSast = OfflineCheckIn.Format(OfflineCheckInQueue.SastNow());
                item.ResolutionNote = note;
                File.WriteAllText(Path.Combine(folder, Path.GetFileName(path)), Serialize(item));
                if (File.Exists(path)) File.Delete(path);
            }
        }

        // Processed files hold people's personal details (POPIA), so they
        // are kept only as a short audit trail.
        public static void PurgeProcessed(int olderThanDays)
        {
            try
            {
                if (!Directory.Exists(ProcessedFolder)) return;
                DateTime cutoff = DateTime.Now.AddDays(-olderThanDays);
                foreach (string file in Directory.GetFiles(ProcessedFolder, "*.json"))
                {
                    if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("OfflineEventQueue.PurgeProcessed failed: " + ex);
            }
        }

        private static string Serialize(object item)
        {
            return new JavaScriptSerializer().Serialize(item);
        }
    }

    // The last known copy of the active events and their forms, so attendees
    // still see the events list and the form while the database is down.
    // Refreshed from the database at most once a minute (and straight after
    // an Admin changes an event).
    public static class EventCache
    {
        private static readonly object CacheLock = new object();
        private static long _lastRefreshTicks;
        private static List<EventModel> _memory;

        public class CachedEvent
        {
            public int Id { get; set; }
            public string Title { get; set; }
            public string Venue { get; set; }
            public string Description { get; set; }
            public string StartsAt { get; set; }
            public string EndsAt { get; set; }
            public string ConsentText { get; set; }
            public List<EventFieldModel> Fields { get; set; }
        }

        private static string CacheFile { get { return Path.Combine(OfflineEventQueue.CacheFolder, "active-events.json"); } }

        public static bool IsDue
        {
            get { return DateTime.UtcNow.Ticks - System.Threading.Interlocked.Read(ref _lastRefreshTicks) > TimeSpan.FromMinutes(1).Ticks; }
        }

        // An Admin changed an event: refresh on the next public page view.
        public static void MarkStale()
        {
            System.Threading.Interlocked.Exchange(ref _lastRefreshTicks, 0L);
        }

        public static void Save(List<EventModel> activeEvents)
        {
            try
            {
                var data = activeEvents.Select(e => new CachedEvent
                {
                    Id = e.Id,
                    Title = e.Title,
                    Venue = e.Venue,
                    Description = e.Description,
                    StartsAt = OfflineCheckIn.Format(e.StartsAt),
                    EndsAt = OfflineCheckIn.Format(e.EndsAt),
                    ConsentText = e.ConsentText,
                    Fields = e.Fields
                }).ToList();

                lock (CacheLock)
                {
                    Directory.CreateDirectory(OfflineEventQueue.CacheFolder);
                    File.WriteAllText(CacheFile + ".tmp", new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(data));
                    if (File.Exists(CacheFile)) File.Delete(CacheFile);
                    File.Move(CacheFile + ".tmp", CacheFile);
                    _memory = activeEvents;
                }
                System.Threading.Interlocked.Exchange(ref _lastRefreshTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("EventCache.Save failed: " + ex);
            }
        }

        // When the offline copy was last written, and how many events it
        // holds (null when there's no copy yet) - for the Events page.
        public static DateTime? LastSaved(out int eventCount)
        {
            eventCount = 0;
            try
            {
                if (!File.Exists(CacheFile)) return null;
                eventCount = Load().Count;
                return File.GetLastWriteTime(CacheFile);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The cached active events (empty if there's no cache yet).
        public static List<EventModel> Load()
        {
            lock (CacheLock)
            {
                if (_memory != null) return _memory;
                try
                {
                    if (!File.Exists(CacheFile)) return new List<EventModel>();
                    var data = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<CachedEvent>>(File.ReadAllText(CacheFile));
                    _memory = (data ?? new List<CachedEvent>()).Select(c => new EventModel
                    {
                        Id = c.Id,
                        Title = c.Title,
                        Venue = c.Venue,
                        Description = c.Description,
                        StartsAt = DateTime.ParseExact(c.StartsAt, OfflineCheckIn.TimeFormat, CultureInfo.InvariantCulture),
                        EndsAt = DateTime.ParseExact(c.EndsAt, OfflineCheckIn.TimeFormat, CultureInfo.InvariantCulture),
                        IsActive = true,
                        ConsentText = c.ConsentText,
                        Fields = c.Fields ?? new List<EventFieldModel>()
                    }).ToList();
                    return _memory;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("EventCache.Load failed: " + ex);
                    return new List<EventModel>();
                }
            }
        }
    }
}

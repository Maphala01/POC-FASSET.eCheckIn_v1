using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Web.Mvc;
using System.Web.Script.Serialization;
using FASSET.eCheckIn_v1.Data_Access_Layer;
using FASSET.eCheckIn_v1.Models;
using FASSET.eCheckIn_v1.Services;

namespace FASSET.eCheckIn_v1.Controllers
{
    // Digital event registers.
    //
    // Public (no sign-in) - what people see after scanning the QR code:
    //   /Events/Welcome          "FASSET employees" (existing check-in) or "Events"
    //   /Events                  events whose register is open right now
    //   /Events/Register/5       the event's form
    //   /Events/Thanks/5         after submitting
    //
    // If the database can't be reached, the public pages keep working from
    // the last known copy of the active events (EventCache) and new
    // registrations are queued to App_Data (OfflineEventQueue), then written
    // in by OfflineSyncService when the database is back - the same way
    // offline check-ins work.
    //
    // Admin only - building forms and reading responses:
    //   /Events/Manage, /Events/Create, /Events/Edit/5, /Events/Responses/5,
    //   /Events/Export/5 and the POST actions below.
    public class EventsController : Controller
    {
        private const string DateTimeInput = "yyyy-MM-ddTHH:mm";
        private readonly EventsDal _events = new EventsDal();

        // ================= Public =================

        // The page the QR code opens. Anything on the QR link (e.g. a code
        // the check-in page expects) is passed on to the check-in page.
        public ActionResult Welcome()
        {
            string query = Request.Url != null ? Request.Url.Query : "";
            ViewBag.CheckInUrl = Url.Action("Index", "Registration") + query;
            bool fromCache;
            ViewBag.OpenCount = OpenEvents(out fromCache).Count;
            return View();
        }

        // Events whose register is open now.
        public ActionResult Index()
        {
            ViewBag.WelcomeUrl = Url.Action("Welcome");
            bool fromCache;
            return View(OpenEvents(out fromCache));
        }

        // GET: Events/Register/5  (preview=true lets an Admin see a form
        // that isn't open yet)
        public ActionResult Register(int? id, bool? preview)
        {
            if (!id.HasValue) return RedirectToAction("Index");
            bool fromCache;
            var ev = LoadEvent(id.Value, out fromCache);
            if (ev == null) return HttpNotFound();

            bool isPreview = preview == true && IsAdmin();
            if (!isPreview && !ev.IsOpenAt(EventsDal.SastNow()))
                return View("Closed", ev);

            ViewBag.IsPreview = isPreview;
            ViewBag.Values = new Dictionary<int, string[]>();
            ViewBag.Errors = new Dictionary<int, string>();
            return View(ev);
        }

        // POST: Events/Register/5
        [HttpPost]
        [ValidateLoginAntiForgeryToken]
        [ValidateInput(false)] // answers may contain < or &; Razor encodes everything on output
        public ActionResult Register(int id, FormCollection form)
        {
            bool fromCache;
            var ev = LoadEvent(id, out fromCache);
            if (ev == null) return HttpNotFound();
            if (!ev.IsOpenAt(EventsDal.SastNow())) return View("Closed", ev);

            // Hidden field real people never fill in; bots usually do.
            if (!string.IsNullOrEmpty(form["website"]))
                return RedirectToAction("Thanks", new { id = id });

            var raw = new Dictionary<int, string[]>();
            foreach (var field in ev.Fields)
            {
                var values = form.GetValues("f_" + field.Id);
                if (values != null) raw[field.Id] = values;
            }

            Dictionary<int, string> cleaned;
            var errors = EventFormValidator.Validate(ev.Fields, raw, out cleaned);
            bool consent = string.Equals(form["consent"], "true", StringComparison.OrdinalIgnoreCase);

            double? lat = ParseCoordinate(form["lat"]);
            double? lng = ParseCoordinate(form["lng"]);
            double? acc = ParseCoordinate(form["acc"]);
            bool hasLocation = lat.HasValue && lng.HasValue;

            string formError = null;
            if (!consent) formError = "Please tick the consent box at the bottom to continue.";
            if (ev.RequireLocation && !hasLocation)
                formError = "Please share your location to continue - tap the location button near the bottom of the form.";
            if (errors.Count > 0) formError = "Please check the highlighted " + (errors.Count == 1 ? "answer" : errors.Count + " answers") + ".";

            if (formError == null)
            {
                // One registration per email address per event (the first Email field).
                var emailField = ev.Fields.FirstOrDefault(f => f.FieldType == EventFieldTypes.Email);
                string dedupeKey = null;
                string email;
                if (emailField != null && cleaned.TryGetValue(emailField.Id, out email))
                    dedupeKey = email.Trim().ToLowerInvariant();

                string saveError;
                var result = SaveOrQueue(ev, cleaned, dedupeKey, consent, lat, lng, acc, out saveError);
                if (result == EventSubmitResult.Saved)
                    return RedirectToAction("Thanks", new { id = ev.Id });

                if (saveError != null)
                {
                    formError = saveError;
                }
                else
                {
                    formError = "You've already registered for this event with " + cleaned[emailField.Id] + ". There's no need to register again.";
                    ViewBag.Duplicate = true;
                }
            }

            ViewBag.IsPreview = false;
            ViewBag.Values = raw;
            ViewBag.Errors = errors;
            ViewBag.FormError = formError;
            ViewBag.ConsentChecked = consent;
            ViewBag.HasLocation = hasLocation;
            ViewBag.Lat = lat; ViewBag.Lng = lng; ViewBag.Acc = acc;
            return View(ev);
        }

        public ActionResult Thanks(int? id)
        {
            if (!id.HasValue) return RedirectToAction("Welcome");
            bool fromCache;
            var ev = LoadEvent(id.Value, out fromCache);
            if (ev == null) return HttpNotFound();
            ViewBag.WelcomeUrl = Url.Action("Welcome");
            return View(ev);
        }

        // ================= Admin =================

        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Manage()
        {
            int cachedCount;
            ViewBag.CacheSavedAt = EventCache.LastSaved(out cachedCount);
            ViewBag.CacheCount = cachedCount;
            ViewBag.Now = EventsDal.SastNow();
            return View(_events.GetEvents(true));
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Create()
        {
            var today = EventsDal.SastNow().Date;
            var ev = new EventModel
            {
                StartsAt = today.AddHours(8),
                EndsAt = today.AddHours(17),
                IsActive = true
            };
            var starter = new List<EventFieldInput>
            {
                new EventFieldInput { Label = "Full name", FieldType = EventFieldTypes.Text, IsRequired = true, MaxLength = 150 },
                new EventFieldInput { Label = "Email", FieldType = EventFieldTypes.Email, IsRequired = true, Placeholder = "name@company.co.za" },
                new EventFieldInput { Label = "Phone", FieldType = EventFieldTypes.Phone, Placeholder = "082 123 4567" },
                new EventFieldInput { Label = "Organisation", FieldType = EventFieldTypes.Text, MaxLength = 200 }
            };
            return EditorView(ev, starter, null);
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Edit(int? id)
        {
            if (!id.HasValue) return RedirectToAction("Manage");
            var ev = _events.GetEvent(id.Value);
            if (ev == null) return HttpNotFound();
            return EditorView(ev, ToInputs(ev.Fields), null);
        }

        // POST: Events/Save - the whole event and its form in one go. The
        // form builder sends the fields as JSON in fieldsJson.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        [ValidateInput(false)] // labels/options may contain characters like < or &; they're always HTML-encoded on output
        public ActionResult Save(int? id, string title, string venue, string description, string startsAt, string endsAt,
            bool? isActive, bool? requireLocation, string consentText, string fieldsJson)
        {
            List<EventFieldInput> fields;
            try
            {
                fields = new JavaScriptSerializer().Deserialize<List<EventFieldInput>>(fieldsJson ?? "[]") ?? new List<EventFieldInput>();
            }
            catch (Exception)
            {
                fields = new List<EventFieldInput>();
            }

            var ev = new EventModel
            {
                Id = id ?? 0,
                Title = (title ?? "").Trim(),
                Venue = venue,
                Description = description,
                IsActive = isActive == true,
                RequireLocation = requireLocation == true,
                ConsentText = consentText
            };

            DateTime starts, ends;
            bool startsOk = DateTime.TryParseExact(startsAt, DateTimeInput, CultureInfo.InvariantCulture, DateTimeStyles.None, out starts);
            bool endsOk = DateTime.TryParseExact(endsAt, DateTimeInput, CultureInfo.InvariantCulture, DateTimeStyles.None, out ends);
            ev.StartsAt = startsOk ? starts : EventsDal.SastNow().Date.AddHours(8);
            ev.EndsAt = endsOk ? ends : ev.StartsAt.AddHours(9);

            string error = null;
            if (ev.Title.Length == 0) error = "Give the event a name.";
            else if (ev.Title.Length > 200) error = "Keep the event name to 200 characters.";
            else if (!startsOk || !endsOk) error = "Set when the register opens and closes.";
            else if (ev.EndsAt <= ev.StartsAt) error = "The register must close after it opens.";
            else error = EventFormValidator.CheckFieldDefinitions(fields);

            if (error == null && ev.Id > 0 && _events.GetEvent(ev.Id) == null)
                return HttpNotFound();

            if (error != null)
                return EditorView(ev, fields, error);

            int savedId = _events.SaveEvent(ev, fields, User.Identity.Name);
            RefreshOfflineCopy();
            TempData["UsersMessage"] = "Saved '" + ev.Title + "'.";
            return RedirectToAction("Edit", new { id = savedId });
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SetActive(int id, bool isActive, string from)
        {
            var ev = _events.GetEvent(id);
            if (ev == null) return HttpNotFound();
            _events.SetEventActive(id, isActive);
            RefreshOfflineCopy();
            TempData["UsersMessage"] = isActive
                ? "'" + ev.Title + "' is switched on. People can register between " + ev.StartsAt.ToString("d MMM HH:mm") + " and " + ev.EndsAt.ToString("d MMM HH:mm") + "."
                : "'" + ev.Title + "' is switched off. Nobody can register until you switch it on again.";
            return from == "edit" ? RedirectToAction("Edit", new { id = id }) : RedirectToAction("Manage");
        }

        // POST: Events/RefreshOffline - writes the offline copy now (it's
        // also written automatically whenever an event is saved, switched
        // on/off, copied or deleted).
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RefreshOffline()
        {
            int count;
            if (RefreshOfflineCopy(out count))
                TempData["UsersMessage"] = "Offline copy updated: " + count + (count == 1 ? " active event" : " active events") + " and their forms.";
            else
                TempData["UsersError"] = "Couldn't update the offline copy. Check that the site can write to App_Data.";
            return RedirectToAction("Manage");
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Copy(int id)
        {
            int newId = _events.CopyEvent(id, User.Identity.Name);
            RefreshOfflineCopy();
            TempData["UsersMessage"] = "Copied. Change the name and dates, then switch it on when it's ready.";
            return RedirectToAction("Edit", new { id = newId });
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult Delete(int id)
        {
            var ev = _events.GetEvent(id);
            if (ev == null) return HttpNotFound();
            _events.DeleteEvent(id);
            RefreshOfflineCopy();
            TempData["UsersMessage"] = "Deleted '" + ev.Title + "'.";
            return RedirectToAction("Manage");
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Responses(int? id)
        {
            if (!id.HasValue) return RedirectToAction("Manage");
            var ev = _events.GetEvent(id.Value);
            if (ev == null) return HttpNotFound();
            ViewBag.Columns = _events.GetFieldsForResponses(id.Value);
            ViewBag.Registrations = _events.GetRegistrations(id.Value);
            ViewBag.Now = EventsDal.SastNow();
            ViewBag.PendingOffline = OfflineEventQueue.PendingCountForEvent(id.Value);
            return View(ev);
        }

        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult DeleteRegistration(int id, int registrationId)
        {
            _events.DeleteRegistration(id, registrationId);
            TempData["UsersMessage"] = "Response deleted.";
            return RedirectToAction("Responses", new { id = id });
        }

        // CSV with a UTF-8 marker, so Excel opens it with accents intact.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Export(int? id)
        {
            if (!id.HasValue) return RedirectToAction("Manage");
            var ev = _events.GetEvent(id.Value);
            if (ev == null) return HttpNotFound();
            var columns = _events.GetFieldsForResponses(id.Value);
            var rows = _events.GetRegistrations(id.Value);

            var csv = new StringBuilder();
            var header = new List<string> { "Submitted" };
            header.AddRange(columns.Select(c => c.Label + (c.IsDeleted ? " (removed field)" : "")));
            header.Add("Consent given");
            if (ev.RequireLocation) { header.Add("Latitude"); header.Add("Longitude"); }
            csv.AppendLine(string.Join(",", header.Select(Csv)));

            foreach (var row in rows)
            {
                var cells = new List<string> { row.SubmittedAt.ToString("yyyy-MM-dd HH:mm") };
                foreach (var c in columns)
                {
                    string value;
                    row.Values.TryGetValue(c.Id, out value);
                    cells.Add(value ?? "");
                }
                cells.Add(row.ConsentGiven ? "Yes" : "No");
                if (ev.RequireLocation)
                {
                    cells.Add(row.Latitude.HasValue ? row.Latitude.Value.ToString(CultureInfo.InvariantCulture) : "");
                    cells.Add(row.Longitude.HasValue ? row.Longitude.Value.ToString(CultureInfo.InvariantCulture) : "");
                }
                csv.AppendLine(string.Join(",", cells.Select(Csv)));
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            string safeName = new string(ev.Title.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray()).Trim('_');
            if (safeName.Length > 60) safeName = safeName.Substring(0, 60);
            return File(bytes, "text/csv", "Register_" + safeName + "_" + EventsDal.SastNow().ToString("yyyyMMdd") + ".csv");
        }

        // ================= Helpers =================

        // Events whose register is open now: from the database when it can
        // be reached (refreshing the offline copy once a minute), otherwise
        // from the offline copy.
        private List<EventModel> OpenEvents(out bool fromCache)
        {
            var now = EventsDal.SastNow();
            return ActiveEvents(out fromCache).Where(e => e.IsOpenAt(now)).OrderBy(e => e.StartsAt).ToList();
        }

        private List<EventModel> ActiveEvents(out bool fromCache)
        {
            fromCache = false;
            if (!OfflineCheckInQueue.IsCircuitOpen)
            {
                try
                {
                    List<EventModel> events;
                    if (EventCache.IsDue)
                    {
                        events = _events.GetActiveEventsWithFields();
                        EventCache.Save(events);
                    }
                    else
                    {
                        events = _events.GetEvents(false);
                    }
                    OfflineCheckInQueue.CloseCircuit();
                    return events;
                }
                catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                {
                    OfflineCheckInQueue.OpenCircuit();
                }
            }
            fromCache = true;
            return EventCache.Load();
        }

        // One event with its form, from the database or (when it's down)
        // the offline copy. Null if it doesn't exist / isn't in the copy.
        private EventModel LoadEvent(int id, out bool fromCache)
        {
            fromCache = false;
            if (!OfflineCheckInQueue.IsCircuitOpen)
            {
                try
                {
                    var ev = _events.GetEvent(id);
                    OfflineCheckInQueue.CloseCircuit();
                    return ev;
                }
                catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                {
                    OfflineCheckInQueue.OpenCircuit();
                }
            }
            fromCache = true;
            return EventCache.Load().FirstOrDefault(e => e.Id == id);
        }

        // Writes the registration, or queues it if the database can't be
        // reached. Returns Duplicate (saveError null) if this email has
        // already registered - in the database or in the queue. saveError is
        // set only if it couldn't be saved anywhere.
        private EventSubmitResult SaveOrQueue(EventModel ev, Dictionary<int, string> cleaned, string dedupeKey, bool consent,
            double? lat, double? lng, double? acc, out string saveError)
        {
            saveError = null;
            if (OfflineEventQueue.IsQueuedDuplicate(ev.Id, dedupeKey))
                return EventSubmitResult.Duplicate;

            DateTime submittedAt = EventsDal.SastNow();
            string reason = "Database was unreachable moments ago - queued without retrying.";

            if (!OfflineCheckInQueue.IsCircuitOpen)
            {
                try
                {
                    var result = _events.SaveRegistration(ev.Id, cleaned, dedupeKey, consent, Request.UserHostAddress, submittedAt, lat, lng, acc);
                    OfflineCheckInQueue.CloseCircuit();
                    OfflineSyncService.TriggerIfPending(); // the database works: catch up on anything queued
                    return result;
                }
                catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                {
                    OfflineCheckInQueue.OpenCircuit();
                    reason = ex.Message;
                }
            }

            var item = new OfflineEventRegistration
            {
                EventId = ev.Id,
                EventTitle = ev.Title,
                DedupeKey = dedupeKey,
                ConsentGiven = consent,
                IpAddress = Request.UserHostAddress,
                SubmittedAtSast = OfflineCheckIn.Format(submittedAt),
                Latitude = lat,
                Longitude = lng,
                LocationAccuracy = acc
            };
            foreach (var pair in cleaned) item.Values[pair.Key.ToString(CultureInfo.InvariantCulture)] = pair.Value;

            if (OfflineEventQueue.TryEnqueue(item, reason))
            {
                OfflineSyncService.EnsureRunning();
                return EventSubmitResult.Saved;
            }

            saveError = "Sorry, we couldn't save your registration just now. Please try again in a minute, or ask the organiser for the paper register.";
            return EventSubmitResult.Duplicate;
        }

        // Saves the active events and their forms for offline use. Called
        // after every Admin change (the database is up then), so the copy is
        // always current without anyone having to remember.
        private bool RefreshOfflineCopy()
        {
            int count;
            return RefreshOfflineCopy(out count);
        }

        private bool RefreshOfflineCopy(out int count)
        {
            count = 0;
            try
            {
                var active = _events.GetActiveEventsWithFields();
                EventCache.Save(active);
                count = active.Count;
                int saved;
                return EventCache.LastSaved(out saved).HasValue;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("RefreshOfflineCopy failed: " + ex);
                EventCache.MarkStale(); // try again on the next public page view
                return false;
            }
        }

        private bool IsAdmin()
        {
            return User != null && User.Identity.IsAuthenticated && User.IsInRole(AppRoles.Admin);
        }

        private ActionResult EditorView(EventModel ev, List<EventFieldInput> fields, string error)
        {
            ViewBag.FieldsJson = new JavaScriptSerializer().Serialize(fields ?? new List<EventFieldInput>());
            ViewBag.FieldTypes = EventFieldTypes.All;
            ViewBag.ErrorMessage = error;
            ViewBag.WideContent = true;
            return View("Edit", ev);
        }

        private static List<EventFieldInput> ToInputs(IEnumerable<EventFieldModel> fields)
        {
            return fields.Select(f => new EventFieldInput
            {
                Id = f.Id,
                Label = f.Label,
                FieldType = f.FieldType,
                IsRequired = f.IsRequired,
                Placeholder = f.Placeholder,
                HelpText = f.HelpText,
                Options = f.Options,
                MaxLength = f.MaxLength
            }).ToList();
        }

        // Parses a coordinate the browser posted; ignores anything odd.
        private static double? ParseCoordinate(string value)
        {
            double d;
            if (!string.IsNullOrWhiteSpace(value) &&
                double.TryParse(value, System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out d)
                && !double.IsNaN(d) && !double.IsInfinity(d))
                return d;
            return null;
        }

        // One CSV cell. Values that Excel would treat as a formula get a
        // leading apostrophe so they show as text.
        private static string Csv(string value)
        {
            value = value ?? "";
            if (value.Length > 0 && "=+-@\t\r".IndexOf(value[0]) >= 0) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}

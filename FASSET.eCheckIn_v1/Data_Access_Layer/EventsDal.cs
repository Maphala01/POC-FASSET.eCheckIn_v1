using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using FASSET.eCheckIn_v1.Models;

namespace FASSET.eCheckIn_v1.Data_Access_Layer
{
    // Data access for event registers (needs SQL/007_event_registers.sql).
    // Kept separate from dal.cs so the check-in code isn't touched.
    public class EventsDal
    {
        private readonly string _connectionString;

        public EventsDal()
        {
            // Short connect timeout (as for check-ins) so "database down" is
            // noticed in seconds and the offline copy/queue takes over.
            _connectionString = FASSET.eCheckIn_v1.Services.OfflineCheckInQueue.CapConnectTimeout(
                ConfigurationManager.ConnectionStrings["DefaultConnection"].ConnectionString, 8);
        }

        // True once SQL/008 has added the location columns. Until then the
        // feature is simply off, so events still work before 008 is run.
        private static volatile bool _locationColumnsFound;

        private bool HasLocationColumns(SqlConnection openConnection, SqlTransaction tx = null)
        {
            if (_locationColumnsFound) return true;
            var check = new SqlCommand(
                "SELECT CASE WHEN COL_LENGTH('dbo.Events','RequireLocation') IS NOT NULL AND COL_LENGTH('dbo.EventRegistrations','Latitude') IS NOT NULL THEN 1 ELSE 0 END",
                openConnection, tx);
            bool found = Convert.ToInt32(check.ExecuteScalar()) == 1;
            if (found) _locationColumnsFound = true;
            return found;
        }

        private static string LocationColumn(bool hasLocation)
        {
            return hasLocation ? "e.RequireLocation" : "CAST(0 AS BIT) AS RequireLocation";
        }

        // ---- Events ----

        // includeInactive = false: only active events (for the public list).
        public List<EventModel> GetEvents(bool includeInactive)
        {
            var result = new List<EventModel>();
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand(
                    @"SELECT e.Id, e.Title, e.Venue, e.Description, e.StartsAt, e.EndsAt, e.IsActive, " + LocationColumn(HasLocationColumns(connection)) + @", e.ConsentText,
                             e.CreatedBy, e.CreatedAt, e.UpdatedAt,
                             (SELECT COUNT(1) FROM dbo.EventRegistrations r WHERE r.EventId = e.Id) AS RegistrationCount
                      FROM dbo.Events e
                      WHERE e.IsDeleted = 0 AND (@IncludeInactive = 1 OR e.IsActive = 1)
                      ORDER BY e.StartsAt DESC, e.Id DESC",
                    connection);
                command.Parameters.Add("@IncludeInactive", SqlDbType.Bit).Value = includeInactive;
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read()) result.Add(ReadEvent(reader, true));
                }
            }
            return result;
        }

        // One event with its live fields, or null.
        public EventModel GetEvent(int id)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                EventModel ev = null;
                var command = new SqlCommand(
                    @"SELECT e.Id, e.Title, e.Venue, e.Description, e.StartsAt, e.EndsAt, e.IsActive, " + LocationColumn(HasLocationColumns(connection)) + @", e.ConsentText,
                             e.CreatedBy, e.CreatedAt, e.UpdatedAt,
                             (SELECT COUNT(1) FROM dbo.EventRegistrations r WHERE r.EventId = e.Id) AS RegistrationCount
                      FROM dbo.Events e
                      WHERE e.Id = @Id AND e.IsDeleted = 0",
                    connection);
                command.Parameters.AddWithValue("@Id", id);
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read()) ev = ReadEvent(reader, true);
                }
                if (ev == null) return null;
                ev.Fields = GetFields(connection, null, id, false);
                PopulateDbOptions(connection, ev.Fields);
                return ev;
            }
        }

        // Every active event with its live fields - refreshes the offline copy.
        public List<EventModel> GetActiveEventsWithFields()
        {
            var events = GetEvents(false);
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                foreach (var ev in events)
                {
                    ev.Fields = GetFields(connection, null, ev.Id, false);
                    PopulateDbOptions(connection, ev.Fields);
                }
            }
            return events;
        }

        // For replaying queued registrations: does the event still exist
        // (deleted events too - their registrations are still kept), and
        // which of its field ids exist.
        public bool EventExists(int id)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand("SELECT COUNT(1) FROM dbo.Events WHERE Id = @Id", connection);
                command.Parameters.AddWithValue("@Id", id);
                connection.Open();
                return Convert.ToInt32(command.ExecuteScalar()) > 0;
            }
        }

        public HashSet<int> GetAllFieldIds(int eventId)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                return new HashSet<int>(GetFields(connection, null, eventId, true).Select(f => f.Id));
            }
        }

        // All fields of an event, including deleted ones that still have
        // answers (for the responses table and export).
        public List<EventFieldModel> GetFieldsForResponses(int eventId)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                return GetFields(connection, null, eventId, true)
                    .Where(f => !f.IsDeleted || FieldHasAnswers(connection, f.Id))
                    .ToList();
            }
        }

        // Creates or updates an event and its form in one transaction.
        // Fields keep their Id when edited; fields left out are deleted, or
        // just hidden (IsDeleted) if anyone has already answered them.
        // Returns the event's Id.
        public int SaveEvent(EventModel ev, IList<EventFieldInput> fields, string username)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                using (var tx = connection.BeginTransaction())
                {
                    bool hasLoc = HasLocationColumns(connection, tx);
                    string locCol = hasLoc ? ", RequireLocation" : "";
                    string locVal = hasLoc ? ", @RequireLocation" : "";
                    string locSet = hasLoc ? ", RequireLocation = @RequireLocation" : "";
                    int eventId = ev.Id;
                    if (eventId == 0)
                    {
                        var insert = new SqlCommand(
                            @"INSERT INTO dbo.Events (Title, Venue, Description, StartsAt, EndsAt, IsActive, ConsentText" + locCol + @", CreatedBy, CreatedAt)
                              OUTPUT INSERTED.Id
                              VALUES (@Title, @Venue, @Description, @StartsAt, @EndsAt, @IsActive, @ConsentText" + locVal + @", @User, @Now)",
                            connection, tx);
                        AddEventParameters(insert, ev);
                        insert.Parameters.AddWithValue("@User", (object)username ?? DBNull.Value);
                        insert.Parameters.Add("@Now", SqlDbType.DateTime2).Value = SastNow();
                        eventId = Convert.ToInt32(insert.ExecuteScalar());
                    }
                    else
                    {
                        var update = new SqlCommand(
                            @"UPDATE dbo.Events
                              SET Title = @Title, Venue = @Venue, Description = @Description, StartsAt = @StartsAt,
                                  EndsAt = @EndsAt, IsActive = @IsActive, ConsentText = @ConsentText" + locSet + @", UpdatedAt = @Now
                              WHERE Id = @Id AND IsDeleted = 0",
                            connection, tx);
                        AddEventParameters(update, ev);
                        update.Parameters.AddWithValue("@Id", eventId);
                        update.Parameters.Add("@Now", SqlDbType.DateTime2).Value = SastNow();
                        if (update.ExecuteNonQuery() == 0) throw new InvalidOperationException("That event no longer exists.");
                    }

                    var existing = GetFields(connection, tx, eventId, true);
                    var keptIds = new HashSet<int>();

                    for (int i = 0; i < fields.Count; i++)
                    {
                        var f = fields[i];
                        bool hasOptions = EventFieldTypes.HasOptions(f.FieldType);
                        bool hasMax = EventFieldTypes.HasMaxLength(f.FieldType);
                        string options = hasOptions ? string.Join("\n", new EventFieldModel { Options = f.Options }.OptionList) : null;

                        SqlCommand command;
                        if (f.Id > 0 && existing.Any(x => x.Id == f.Id))
                        {
                            keptIds.Add(f.Id);
                            command = new SqlCommand(
                                @"UPDATE dbo.EventFields
                                  SET SortOrder = @Sort, Label = @Label, FieldType = @Type, IsRequired = @Required,
                                      Placeholder = @Placeholder, HelpText = @Help, Options = @Options, MaxLength = @Max, IsDeleted = 0
                                  WHERE Id = @Id AND EventId = @EventId",
                                connection, tx);
                            command.Parameters.AddWithValue("@Id", f.Id);
                        }
                        else
                        {
                            command = new SqlCommand(
                                @"INSERT INTO dbo.EventFields (EventId, SortOrder, Label, FieldType, IsRequired, Placeholder, HelpText, Options, MaxLength)
                                  VALUES (@EventId, @Sort, @Label, @Type, @Required, @Placeholder, @Help, @Options, @Max)",
                                connection, tx);
                        }
                        command.Parameters.AddWithValue("@EventId", eventId);
                        command.Parameters.AddWithValue("@Sort", (i + 1) * 10);
                        command.Parameters.AddWithValue("@Label", f.Label.Trim());
                        command.Parameters.AddWithValue("@Type", f.FieldType);
                        command.Parameters.Add("@Required", SqlDbType.Bit).Value = f.IsRequired;
                        command.Parameters.AddWithValue("@Placeholder", NullIfBlank(f.Placeholder, 200));
                        command.Parameters.AddWithValue("@Help", NullIfBlank(f.HelpText, 400));
                        command.Parameters.AddWithValue("@Options", (object)options ?? DBNull.Value);
                        command.Parameters.AddWithValue("@Max", hasMax && f.MaxLength.HasValue ? (object)f.MaxLength.Value : DBNull.Value);
                        command.ExecuteNonQuery();
                    }

                    foreach (var removed in existing.Where(x => !keptIds.Contains(x.Id) && !x.IsDeleted))
                    {
                        var check = new SqlCommand("SELECT COUNT(1) FROM dbo.EventResponses WHERE FieldId = @Id", connection, tx);
                        check.Parameters.AddWithValue("@Id", removed.Id);
                        bool answered = Convert.ToInt32(check.ExecuteScalar()) > 0;

                        var drop = new SqlCommand(answered
                            ? "UPDATE dbo.EventFields SET IsDeleted = 1 WHERE Id = @Id"
                            : "DELETE FROM dbo.EventFields WHERE Id = @Id", connection, tx);
                        drop.Parameters.AddWithValue("@Id", removed.Id);
                        drop.ExecuteNonQuery();
                    }

                    tx.Commit();
                    return eventId;
                }
            }
        }

        public void SetEventActive(int id, bool isActive)
        {
            Execute("UPDATE dbo.Events SET IsActive = @Active, UpdatedAt = @Now WHERE Id = @Id AND IsDeleted = 0",
                c =>
                {
                    c.Parameters.AddWithValue("@Id", id);
                    c.Parameters.Add("@Active", SqlDbType.Bit).Value = isActive;
                    c.Parameters.Add("@Now", SqlDbType.DateTime2).Value = SastNow();
                });
        }

        // Hides the event everywhere; its registrations stay in the database.
        public void DeleteEvent(int id)
        {
            Execute("UPDATE dbo.Events SET IsDeleted = 1, IsActive = 0, UpdatedAt = @Now WHERE Id = @Id",
                c =>
                {
                    c.Parameters.AddWithValue("@Id", id);
                    c.Parameters.Add("@Now", SqlDbType.DateTime2).Value = SastNow();
                });
        }

        // Copies an event and its form (no registrations), switched off,
        // with " (copy)" on the title. Returns the new Id.
        public int CopyEvent(int id, string username)
        {
            var source = GetEvent(id);
            if (source == null) throw new InvalidOperationException("That event no longer exists.");
            var copy = new EventModel
            {
                Title = (source.Title.Length > 190 ? source.Title.Substring(0, 190) : source.Title) + " (copy)",
                Venue = source.Venue,
                Description = source.Description,
                StartsAt = source.StartsAt,
                EndsAt = source.EndsAt,
                IsActive = false,
                RequireLocation = source.RequireLocation,
                ConsentText = source.ConsentText
            };
            var fields = source.Fields.Select(f => new EventFieldInput
            {
                Label = f.Label,
                FieldType = f.FieldType,
                IsRequired = f.IsRequired,
                Placeholder = f.Placeholder,
                HelpText = f.HelpText,
                Options = f.Options,
                MaxLength = f.MaxLength
            }).ToList();
            return SaveEvent(copy, fields, username);
        }

        // ---- Registrations ----

        // Saves one submitted form. dedupeKey (the lower-cased email) blocks
        // a second registration for the same event; null skips the check.
        // submittedAt: the original time for a replayed offline registration
        // (null = now).
        public EventSubmitResult SaveRegistration(int eventId, Dictionary<int, string> values, string dedupeKey, bool consent, string ipAddress,
            DateTime? submittedAt = null, double? latitude = null, double? longitude = null, double? accuracy = null)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                bool hasLoc = HasLocationColumns(connection);
                using (var tx = connection.BeginTransaction(IsolationLevel.Serializable))
                {
                    if (dedupeKey != null)
                    {
                        var check = new SqlCommand(
                            "SELECT COUNT(1) FROM dbo.EventRegistrations WITH (UPDLOCK, HOLDLOCK) WHERE EventId = @EventId AND DedupeKey = @Key",
                            connection, tx);
                        check.Parameters.AddWithValue("@EventId", eventId);
                        check.Parameters.AddWithValue("@Key", dedupeKey);
                        if (Convert.ToInt32(check.ExecuteScalar()) > 0)
                        {
                            tx.Rollback();
                            return EventSubmitResult.Duplicate;
                        }
                    }

                    int registrationId;
                    try
                    {
                        string locCols = hasLoc ? ", Latitude, Longitude, LocationAccuracy" : "";
                        string locVals = hasLoc ? ", @Lat, @Lng, @Acc" : "";
                        var insert = new SqlCommand(
                            @"INSERT INTO dbo.EventRegistrations (EventId, SubmittedAt, DedupeKey, ConsentGiven, IpAddress" + locCols + @")
                              OUTPUT INSERTED.Id
                              VALUES (@EventId, @Now, @Key, @Consent, @Ip" + locVals + @")",
                            connection, tx);
                        insert.Parameters.AddWithValue("@EventId", eventId);
                        insert.Parameters.Add("@Now", SqlDbType.DateTime2).Value = submittedAt ?? SastNow();
                        insert.Parameters.AddWithValue("@Key", (object)dedupeKey ?? DBNull.Value);
                        insert.Parameters.Add("@Consent", SqlDbType.Bit).Value = consent;
                        insert.Parameters.AddWithValue("@Ip", (object)Truncate(ipAddress, 45) ?? DBNull.Value);
                        if (hasLoc)
                        {
                            insert.Parameters.AddWithValue("@Lat", (object)latitude ?? DBNull.Value);
                            insert.Parameters.AddWithValue("@Lng", (object)longitude ?? DBNull.Value);
                            insert.Parameters.AddWithValue("@Acc", (object)accuracy ?? DBNull.Value);
                        }
                        registrationId = Convert.ToInt32(insert.ExecuteScalar());
                    }
                    catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
                    {
                        // Unique index caught a same-moment duplicate.
                        tx.Rollback();
                        return EventSubmitResult.Duplicate;
                    }

                    foreach (var pair in values)
                    {
                        var answer = new SqlCommand(
                            "INSERT INTO dbo.EventResponses (RegistrationId, FieldId, Value) VALUES (@RegistrationId, @FieldId, @Value)",
                            connection, tx);
                        answer.Parameters.AddWithValue("@RegistrationId", registrationId);
                        answer.Parameters.AddWithValue("@FieldId", pair.Key);
                        answer.Parameters.AddWithValue("@Value", (object)pair.Value ?? DBNull.Value);
                        answer.ExecuteNonQuery();
                    }

                    tx.Commit();
                    return EventSubmitResult.Saved;
                }
            }
        }

        public List<EventRegistrationRow> GetRegistrations(int eventId)
        {
            var rows = new Dictionary<int, EventRegistrationRow>();
            using (var connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                bool hasLoc = HasLocationColumns(connection);
                var registrations = new SqlCommand(
                    "SELECT Id, SubmittedAt, ConsentGiven" + (hasLoc ? ", Latitude, Longitude" : ", CAST(NULL AS FLOAT) AS Latitude, CAST(NULL AS FLOAT) AS Longitude")
                    + " FROM dbo.EventRegistrations WHERE EventId = @EventId ORDER BY SubmittedAt, Id",
                    connection);
                registrations.Parameters.AddWithValue("@EventId", eventId);
                using (var reader = registrations.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var row = new EventRegistrationRow
                        {
                            Id = Convert.ToInt32(reader["Id"]),
                            SubmittedAt = Convert.ToDateTime(reader["SubmittedAt"]),
                            ConsentGiven = Convert.ToBoolean(reader["ConsentGiven"]),
                            Latitude = reader["Latitude"] == DBNull.Value ? (double?)null : Convert.ToDouble(reader["Latitude"]),
                            Longitude = reader["Longitude"] == DBNull.Value ? (double?)null : Convert.ToDouble(reader["Longitude"])
                        };
                        rows[row.Id] = row;
                    }
                }

                var answers = new SqlCommand(
                    @"SELECT a.RegistrationId, a.FieldId, a.Value
                      FROM dbo.EventResponses a
                      JOIN dbo.EventRegistrations r ON r.Id = a.RegistrationId
                      WHERE r.EventId = @EventId",
                    connection);
                answers.Parameters.AddWithValue("@EventId", eventId);
                using (var reader = answers.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        EventRegistrationRow row;
                        if (rows.TryGetValue(Convert.ToInt32(reader["RegistrationId"]), out row))
                            row.Values[Convert.ToInt32(reader["FieldId"])] = reader["Value"] as string;
                    }
                }
            }
            return rows.Values.OrderBy(r => r.SubmittedAt).ThenBy(r => r.Id).ToList();
        }

        public void DeleteRegistration(int eventId, int registrationId)
        {
            // Answers go with it (ON DELETE CASCADE).
            Execute("DELETE FROM dbo.EventRegistrations WHERE Id = @Id AND EventId = @EventId",
                c =>
                {
                    c.Parameters.AddWithValue("@Id", registrationId);
                    c.Parameters.AddWithValue("@EventId", eventId);
                });
        }

        // ---- Helpers ----

        public static DateTime SastNow()
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById("South Africa Standard Time");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
            }
            catch (TimeZoneNotFoundException)
            {
                return DateTime.UtcNow.AddHours(2); // SAST is always UTC+2
            }
        }

        // ---- Options for the searchable employee / department fields ----

        // Active staff as "Name" (with their department in brackets when
        // known, so two people with the same name can be told apart).
        public List<string> GetEmployeeOptions(SqlConnection connection)
        {
            var names = new List<string>();
            var command = new SqlCommand(
                @"WITH emp AS (
                      SELECT LTRIM(RTRIM(e.Name)) AS Name,
                             COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName,
                             ROW_NUMBER() OVER (PARTITION BY LTRIM(RTRIM(e.Name)) ORDER BY e.Id) AS rn
                      FROM [dbo].[Employees] e
                      LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                      WHERE e.IsActive = 1 AND e.Name IS NOT NULL AND LTRIM(RTRIM(e.Name)) <> ''
                  )
                  SELECT Name, DepartmentName FROM emp WHERE rn = 1 ORDER BY Name",
                connection);
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    string name = reader["Name"] as string;
                    string dept = reader["DepartmentName"] as string;
                    names.Add(string.IsNullOrWhiteSpace(dept) ? name : name + " (" + dept.Trim() + ")");
                }
            }
            return names;
        }

        public List<string> GetDepartmentOptions(SqlConnection connection)
        {
            var names = new List<string>();
            var command = new SqlCommand(
                "SELECT DepartmentName FROM [dbo].[Departments] WHERE DepartmentName IS NOT NULL ORDER BY DepartmentName",
                connection);
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (reader["DepartmentName"] != DBNull.Value) names.Add(reader["DepartmentName"].ToString().Trim());
                }
            }
            return names;
        }

        // Fills Options (in memory only - never stored) for employee /
        // department fields, so they render and validate like a dropdown.
        // Loads each list once even if several fields use it.
        public void PopulateDbOptions(SqlConnection connection, List<EventFieldModel> fields)
        {
            if (fields == null) return;
            List<string> employees = null, departments = null;
            foreach (var f in fields)
            {
                if (f.FieldType == EventFieldTypes.Employee)
                    f.Options = string.Join("\n", employees ?? (employees = GetEmployeeOptions(connection)));
                else if (f.FieldType == EventFieldTypes.Department)
                    f.Options = string.Join("\n", departments ?? (departments = GetDepartmentOptions(connection)));
            }
        }

        private static EventModel ReadEvent(SqlDataReader reader, bool withCount)
        {
            return new EventModel
            {
                Id = Convert.ToInt32(reader["Id"]),
                Title = reader["Title"] as string,
                Venue = reader["Venue"] as string,
                Description = reader["Description"] as string,
                StartsAt = Convert.ToDateTime(reader["StartsAt"]),
                EndsAt = Convert.ToDateTime(reader["EndsAt"]),
                IsActive = Convert.ToBoolean(reader["IsActive"]),
                RequireLocation = reader["RequireLocation"] != DBNull.Value && Convert.ToBoolean(reader["RequireLocation"]),
                ConsentText = reader["ConsentText"] as string,
                CreatedBy = reader["CreatedBy"] as string,
                CreatedAt = Convert.ToDateTime(reader["CreatedAt"]),
                UpdatedAt = reader["UpdatedAt"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(reader["UpdatedAt"]),
                RegistrationCount = withCount ? Convert.ToInt32(reader["RegistrationCount"]) : 0
            };
        }

        private static List<EventFieldModel> GetFields(SqlConnection connection, SqlTransaction tx, int eventId, bool includeDeleted)
        {
            var result = new List<EventFieldModel>();
            var command = new SqlCommand(
                @"SELECT Id, EventId, SortOrder, Label, FieldType, IsRequired, Placeholder, HelpText, Options, MaxLength, IsDeleted
                  FROM dbo.EventFields
                  WHERE EventId = @EventId AND (@IncludeDeleted = 1 OR IsDeleted = 0)
                  ORDER BY SortOrder, Id",
                connection, tx);
            command.Parameters.AddWithValue("@EventId", eventId);
            command.Parameters.Add("@IncludeDeleted", SqlDbType.Bit).Value = includeDeleted;
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    result.Add(new EventFieldModel
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        EventId = Convert.ToInt32(reader["EventId"]),
                        SortOrder = Convert.ToInt32(reader["SortOrder"]),
                        Label = reader["Label"] as string,
                        FieldType = reader["FieldType"] as string,
                        IsRequired = Convert.ToBoolean(reader["IsRequired"]),
                        Placeholder = reader["Placeholder"] as string,
                        HelpText = reader["HelpText"] as string,
                        Options = reader["Options"] as string,
                        MaxLength = reader["MaxLength"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["MaxLength"]),
                        IsDeleted = Convert.ToBoolean(reader["IsDeleted"])
                    });
                }
            }
            return result;
        }

        private static bool FieldHasAnswers(SqlConnection connection, int fieldId)
        {
            var command = new SqlCommand("SELECT COUNT(1) FROM dbo.EventResponses WHERE FieldId = @Id", connection);
            command.Parameters.AddWithValue("@Id", fieldId);
            return Convert.ToInt32(command.ExecuteScalar()) > 0;
        }

        private static void AddEventParameters(SqlCommand command, EventModel ev)
        {
            command.Parameters.AddWithValue("@Title", ev.Title.Trim());
            command.Parameters.AddWithValue("@Venue", NullIfBlank(ev.Venue, 200));
            command.Parameters.AddWithValue("@Description", NullIfBlank(ev.Description, 1000));
            command.Parameters.Add("@StartsAt", SqlDbType.DateTime2).Value = ev.StartsAt;
            command.Parameters.Add("@EndsAt", SqlDbType.DateTime2).Value = ev.EndsAt;
            command.Parameters.Add("@IsActive", SqlDbType.Bit).Value = ev.IsActive;
            command.Parameters.Add("@RequireLocation", SqlDbType.Bit).Value = ev.RequireLocation;
            command.Parameters.AddWithValue("@ConsentText", NullIfBlank(ev.ConsentText, 1000));
        }

        private void Execute(string sql, Action<SqlCommand> addParameters)
        {
            using (var connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(sql, connection);
                addParameters(command);
                connection.Open();
                command.ExecuteNonQuery();
            }
        }

        private static object NullIfBlank(string value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) return DBNull.Value;
            return Truncate(value.Trim(), max);
        }

        private static string Truncate(string value, int max)
        {
            if (value == null) return null;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}

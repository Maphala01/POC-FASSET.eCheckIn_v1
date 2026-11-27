using FASSET.eCheckIn_v1.Models;
using FASSET.eCheckIn_v1.Services;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Web;
using System.Web.Mvc;
using System.Web.Services.Description;


namespace FASSET.eCheckIn_v1.Data_Access_Layer
{
    public class dal
    {
        private readonly string _connectionString;
        SqlConnection sql_conn = new SqlConnection(ConfigurationManager.ConnectionStrings["DefaultConnection"].ConnectionString);
        public dal()
        {
            _connectionString = OfflineCheckInQueue.CapConnectTimeout(
                ConfigurationManager.ConnectionStrings["DefaultConnection"].ConnectionString, 8);
        }

        public int SaveRegistration(RegistrationModel model)
        {
            return SaveRegistration(model.Employee, model.Department, model.qrCodeImgUrl, model.QRCodeTotp, model.GeoLocation, "CheckInEmployee", "QR_Registration");
        }

        public int SaveRegistration(Guest_StaffModel model)
        {
            return SaveRegistration(model.Employee, model.Department, model.qrCodeImgUrl, model.QRCodeTotp, model.GeoLocation, "CheckInEmployee", "Manual_Registration");
        }

        private int SaveRegistrationCore(string name, string department, string qrCodeImageUrl, string totp, string geoLocation, string trnsNm, string regType)
        {

            string empName = name;
            string empDepartment = department;
            string empQrCodeImageUrl = qrCodeImageUrl;
            string empGeoLocation = geoLocation;
            //string empTOTP = "NULL";

            // South Africa has no daylight saving, so UTC+2 is always
            // correct - this is used both for the duplicate-check-in
            // guard below and for correcting the timestamp after insert,
            // so neither depends on the SQL Server machine's own clock
            // or timezone configuration (which is what caused the
            // 2-hour-off timestamps - GETDATE() inside the stored
            // procedure returns whatever timezone the server OS is set
            // to, not necessarily SAST).
            DateTime sastNow;
            try
            {
                var sastZone = TimeZoneInfo.FindSystemTimeZoneById("South Africa Standard Time");
                sastNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, sastZone);
            }
            catch (TimeZoneNotFoundException)
            {
                // Fallback if this Windows timezone ID isn't registered on
                // this particular server - SAST is always exactly UTC+2.
                sastNow = DateTime.UtcNow.AddHours(2);
            }

            int res = 0;
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();

                // Guard against duplicate check-ins for the same person on
                // the same (SAST) day - checked BEFORE calling the stored
                // procedure at all, so a second/third submission never
                // reaches the INSERT in the first place, regardless of
                // whatever duplicate-detection logic (or lack of it) exists
                // inside mst_spCheckInEmployee itself.
                int? employeeId = ResolveEmployeeIdByName(empName);
                if (employeeId.HasValue)
                {
                    var dupCheckCmd = new SqlCommand(
                        "SELECT COUNT(1) FROM [dbo].[mst_dailyCheckIn_tbl] WHERE Name = @EmployeeId AND CAST(dateCreated AS DATE) = @Today",
                        connection);
                    dupCheckCmd.Parameters.AddWithValue("@EmployeeId", employeeId.Value);
                    dupCheckCmd.Parameters.AddWithValue("@Today", sastNow.Date);

                    int alreadyCheckedIn = Convert.ToInt32(dupCheckCmd.ExecuteScalar());
                    if (alreadyCheckedIn > 0)
                    {
                        return 0; // "You are checked in already!" - same code the controller already handles
                    }
                }

                SqlCommand sql_cmd = new SqlCommand("mst_spCheckInEmployee", connection);
                sql_cmd.CommandType = CommandType.StoredProcedure;

                sql_cmd.Parameters.AddWithValue("@Name", empName);
                sql_cmd.Parameters.AddWithValue("@Department", empDepartment);
                sql_cmd.Parameters.AddWithValue("@QRCodeImageUrl", empQrCodeImageUrl);
                sql_cmd.Parameters.AddWithValue("@RegistrationType", regType);
                sql_cmd.Parameters.AddWithValue("@TrnsNm", trnsNm);
                sql_cmd.Parameters.AddWithValue("@GeoLocation", empGeoLocation);

                // 🔧 Explicit OUTPUT parameter
                SqlParameter outputParam = new SqlParameter("@IsVld", SqlDbType.Int)
                {
                    Direction = ParameterDirection.Output
                };
                sql_cmd.Parameters.Add(outputParam);

                sql_cmd.ExecuteNonQuery();

                res = Convert.ToInt32(outputParam.Value);

                // Correct the just-inserted row's timestamp to real SAST
                // time, rather than trusting whatever GETDATE() returned
                // inside the stored procedure. Best-effort: if this fails
                // for any reason, the check-in itself still succeeded, so
                // it's wrapped separately and never surfaces as an error
                // to the person checking in.
                if (res == 99)
                {
                    try
                    {
                        var identityCmd = new SqlCommand("SELECT CAST(SCOPE_IDENTITY() AS INT)", connection);
                        var newIdObj = identityCmd.ExecuteScalar();
                        if (newIdObj != null && newIdObj != DBNull.Value)
                        {
                            var fixTimestampCmd = new SqlCommand(
                                "UPDATE [dbo].[mst_dailyCheckIn_tbl] SET dateCreated = @DateCreated WHERE Id = @Id",
                                connection);
                            fixTimestampCmd.Parameters.AddWithValue("@DateCreated", sastNow);
                            fixTimestampCmd.Parameters.AddWithValue("@Id", Convert.ToInt32(newIdObj));
                            fixTimestampCmd.ExecuteNonQuery();
                        }
                    }
                    catch
                    {
                        // Timestamp correction is best-effort - never let it
                        // fail a check-in that already succeeded.
                    }
                }
            }
            return res;
        }


        // Returned by SaveRegistration when the database was unreachable and the
        // check-in was saved to the offline queue instead (99 = written, 0/-1/-2/-3 = existing codes).
        public const int OfflineQueuedCode = 100;

        // Wrapper around the original logic. Normal behaviour is unchanged; only a
        // database-connectivity failure diverts the check-in to the offline queue.
        private int SaveRegistration(string name, string department, string qrCodeImageUrl, string totp, string geoLocation, string trnsNm, string regType)
        {
            // The time the person actually pressed Check In - this is what gets
            // written to dateCreated later, not the time of the replay.
            DateTime attemptedAt = OfflineCheckInQueue.SastNow();
            string reason = "unknown";

            if (OfflineCheckInQueue.IsCircuitOpen)
            {
                reason = "Database was unreachable moments ago - queued without retrying.";
            }
            else
            {
                try
                {
                    int result = SaveRegistrationCore(name, department, qrCodeImageUrl, totp, geoLocation, trnsNm, regType);
                    OfflineCheckInQueue.CloseCircuit();
                    return result;
                }
                catch (Exception ex) when (OfflineCheckInQueue.IsConnectivityFailure(ex))
                {
                    OfflineCheckInQueue.OpenCircuit();
                    reason = ex.Message;
                }
            }

            var item = new OfflineCheckIn
            {
                Employee = name,
                Department = department,
                QrCodeImageUrl = qrCodeImageUrl,
                QrCodeTotp = totp,
                GeoLocation = geoLocation,
                RegistrationType = regType,
                TransactionName = trnsNm,
                CheckInTimeSast = OfflineCheckIn.Format(attemptedAt)
            };

            if (OfflineCheckInQueue.TryEnqueue(item, reason))
            {
                OfflineSyncService.EnsureRunning();
                return OfflineQueuedCode;
            }

            // Couldn't even write to disk: never claim it was recorded.
            throw new InvalidOperationException("The database is unreachable and the offline queue could not be written: " + reason);
        }

        // Writes one queued check-in into the database through the SAME stored
        // procedure as a live check-in, passing the ORIGINAL check-in time so the
        // procedure uses it for both the row's dateCreated and its own
        // "already checked in that day" test (both otherwise use GETDATE(), which
        // would stamp a replayed row with today's date and wrongly reject
        // yesterday's item if the person has since checked in today).
        //
        // REQUIRES the mst_spCheckInEmployee change (new optional @CheckInTime
        // parameter) - see the two-line ALTER PROCEDURE edit in the notes.
        //
        // Returns 99 = written; 0 = already checked in that day (alreadyExisted is
        // true when this C# guard caught it before calling the procedure); anything
        // else is the procedure's own code (-1 department not found, -2 user not
        // found, -3 insert failed). Throws on connectivity failure (caller leaves the
        // item queued) and throws OfflineSyncSetupException if the procedure hasn't
        // been updated yet (caller leaves everything queued).
        public int ReplayOfflineCheckIn(OfflineCheckIn item, out bool alreadyExisted)
        {
            alreadyExisted = false;
            DateTime checkInTime = item.GetCheckInTime();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();

                int? employeeId = ResolveEmployeeIdByName(item.Employee);
                if (employeeId.HasValue)
                {
                    var dupCheckCmd = new SqlCommand(
                        "SELECT COUNT(1) FROM [dbo].[mst_dailyCheckIn_tbl] WHERE Name = @EmployeeId AND CAST(dateCreated AS DATE) = @Day",
                        connection);
                    dupCheckCmd.Parameters.AddWithValue("@EmployeeId", employeeId.Value);
                    dupCheckCmd.Parameters.AddWithValue("@Day", checkInTime.Date);

                    if (Convert.ToInt32(dupCheckCmd.ExecuteScalar()) > 0)
                    {
                        alreadyExisted = true;
                        return 0;
                    }
                }

                SqlCommand sql_cmd = new SqlCommand("mst_spCheckInEmployee", connection);
                sql_cmd.CommandType = CommandType.StoredProcedure;
                sql_cmd.Parameters.AddWithValue("@Name", item.Employee);
                sql_cmd.Parameters.AddWithValue("@Department", item.Department);
                sql_cmd.Parameters.AddWithValue("@QRCodeImageUrl", item.QrCodeImageUrl);
                sql_cmd.Parameters.AddWithValue("@RegistrationType", item.RegistrationType);
                sql_cmd.Parameters.AddWithValue("@TrnsNm", item.TransactionName);
                sql_cmd.Parameters.AddWithValue("@GeoLocation", item.GeoLocation);
                sql_cmd.Parameters.Add("@CheckInTime", SqlDbType.DateTime).Value = checkInTime;
                SqlParameter outputParam = new SqlParameter("@IsVld", SqlDbType.Int) { Direction = ParameterDirection.Output };
                sql_cmd.Parameters.Add(outputParam);

                try
                {
                    sql_cmd.ExecuteNonQuery();
                }
                catch (SqlException ex) when (ex.Number == 8144 || ex.Number == 8145)
                {
                    // 8145 = "@CheckInTime is not a parameter for procedure ...", 8144 = too many arguments.
                    throw new OfflineSyncSetupException(
                        "mst_spCheckInEmployee has not been updated to accept @CheckInTime yet - run the ALTER PROCEDURE change, then sync again. Queued check-ins are safe and untouched.");
                }

                return Convert.ToInt32(outputParam.Value);
            }
        }

        // Active employees with their (resolved) department name - feeds the offline
        // snapshot used by the check-in form's autocomplete.
        public List<KeyValuePair<string, string>> GetActiveEmployeesWithDepartment()
        {
            var result = new List<KeyValuePair<string, string>>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT e.Name, COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName
                      FROM [dbo].[Employees] e
                      LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                      WHERE e.IsActive = 1
                      ORDER BY e.Name ASC",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new KeyValuePair<string, string>(reader["Name"].ToString(), reader["DepartmentName"] as string));
                }
            }
            return result;
        }

        // NOTE: intentionally NOT filtered to IsActive=1 - this feeds
        // schedule-vs-actual reporting math (expected days, By Month's
        // Planned Seat-Days, etc.) for a specific historical date range.
        // An employee who has since gone inactive but was scheduled during
        // that range should still show up correctly in those numbers.
        public List<ScheduledDayRow> GetScheduledDays(DateTime startDate, DateTime endDateExclusive, string department)
        {
            var rows = new List<ScheduledDayRow>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                // DepartmentName is resolved the same way as
                // GetCheckInReportData (numeric codes -> Departments name),
                // so department filters and role scoping match on both sides.
                string sql = @"
                    SELECT
                        s.EmployeeId, e.Name AS EmployeeName, s.ScheduleDate, s.HostLocation,
                        COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName
                    FROM [dbo].Schedules s
                    JOIN [dbo].[Employees] e ON e.Id = s.EmployeeId
                    LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                    WHERE s.ScheduleDate >= @StartDate AND s.ScheduleDate < @EndDateExclusive AND s.IsVacant = 0 AND s.IsPublicHoliday = 0
                      AND (@Department IS NULL OR COALESCE(d.DepartmentName, e.DepartmentName) = @Department)";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@StartDate", startDate.Date);
                command.Parameters.AddWithValue("@EndDateExclusive", endDateExclusive.Date);
                command.Parameters.AddWithValue("@Department", (object)department ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new ScheduledDayRow
                    {
                        EmployeeId = Convert.ToInt32(reader["EmployeeId"]),
                        EmployeeName = reader["EmployeeName"] as string,
                        ScheduleDate = Convert.ToDateTime(reader["ScheduleDate"]),
                        HostLocation = reader["HostLocation"] as string,
                        DepartmentName = reader["DepartmentName"] as string
                    });
                }
            }

            return rows;
        }

        public List<string> GetDistinctRawGeoLocations()
        {
            var locations = new List<string>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT DISTINCT GeoLocation FROM [dbo].[mst_dailyCheckIn_tbl] WHERE GeoLocation IS NOT NULL",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    locations.Add(reader["GeoLocation"].ToString());
                }
            }

            return locations;
        }

        public List<SiteInfo> GetSites()
        {
            var sites = new List<SiteInfo>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT Id, SiteName, Latitude, Longitude, RadiusMeters FROM [dbo].[mst_Sites]",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    sites.Add(new SiteInfo
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        SiteName = reader["SiteName"].ToString(),
                        Latitude = Convert.ToDouble(reader["Latitude"]),
                        Longitude = Convert.ToDouble(reader["Longitude"]),
                        RadiusMeters = Convert.ToInt32(reader["RadiusMeters"])
                    });
                }
            }
            return sites;
        }

        public int SaveRegistration_Guest(Guest_StaffModel model)
        {
            if (model.capacity.Equals("On my own behalf"))
            {
                string defaultCompany = "Not Applicable";
                model.Company = defaultCompany;
            }


            int res = 0;
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                SqlCommand sql_cmd = new SqlCommand("mst_spCheckInGuest", connection);
                sql_cmd.CommandType = CommandType.StoredProcedure;
                sql_cmd.Parameters.AddWithValue("@guest_capacity", model.capacity);
                sql_cmd.Parameters.AddWithValue("@guest_company", model.Company);
                sql_cmd.Parameters.AddWithValue("@guest_title", model.Title);
                sql_cmd.Parameters.AddWithValue("@guest_name", model.guestName);
                sql_cmd.Parameters.AddWithValue("@guest_email", model.guestEmail);
                sql_cmd.Parameters.AddWithValue("@guest_enquiryType", model.enquiryType);
                sql_cmd.Parameters.AddWithValue("@TrnsNm", "CheckInGuest");
                SqlParameter outputParam = new SqlParameter("@IsVld", SqlDbType.Int)
                {
                    Direction = ParameterDirection.Output
                };
                sql_cmd.Parameters.Add(outputParam);

                connection.Open();
                sql_cmd.ExecuteNonQuery();

                // Get the output parameter value
                res = Convert.ToInt32(outputParam.Value);
                return res;
            }
        }

        public List<Title> GetTitle()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT title_type FROM mst_person_title", connection);
                var reader = command.ExecuteReader();
                var titles = new List<Title>();

                while (reader.Read())
                {
                    titles.Add(new Title { TitleName = reader["title_type"].ToString() });
                }
                return titles;
            }
        }

        public List<EnquiryType> GetEnquiryType()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT enquiry_type FROM mst_enquiry_types", connection);
                var reader = command.ExecuteReader();
                var enquiry_types = new List<EnquiryType>();

                while (reader.Read())
                {
                    enquiry_types.Add(new EnquiryType { EnquiryName = reader["enquiry_type"].ToString() });
                }
                return enquiry_types;
            }
        }


        public List<Department> GetDepartments()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT DepartmentName FROM Departments ORDER BY DepartmentName ASC", connection);
                var reader = command.ExecuteReader();

                var departments = new List<Department>();

                while (reader.Read())
                {
                    departments.Add(new Department { DepartmentName = reader["DepartmentName"].ToString() });
                }

                return departments;
            }
        }

        // NOTE: intentionally NOT filtered to IsActive=1 - this is historical
        // check-in report data for a specific date range. An employee who
        // has since gone inactive still genuinely checked in on those past
        // dates, and that shouldn't disappear from the report.
        //
        // NOTE: some Employees.DepartmentName values are actually
        // Departments.Id stored as literal text (a data-entry artifact from
        // an earlier import), not the department name itself - e.g. "6"
        // instead of "Facilities". The LEFT JOIN + COALESCE below resolves
        // those to the real name via the Departments table, while leaving
        // already-correct text values (e.g. "Finance") untouched.
        public List<CheckInReportRow> GetCheckInReportData(DateTime startDate, DateTime endDate, string department)
        {
            var rows = new List<CheckInReportRow>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    SELECT
                        c.Id,
                        c.dateCreated,
                        e.Name AS EmployeeName,
                        COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName,
                        e.Gender,
                        e.Ethnicity,
                        e.Occupational_Level,
                        e.Position,
                        c.GeoLocation
                    FROM [dbo].[mst_dailyCheckIn_tbl] c
                    JOIN [dbo].[Employees] e ON c.Name = e.Id
                    LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                    WHERE c.dateCreated >= @StartDate
                      AND c.dateCreated < @EndDateExclusive
                      AND (@Department IS NULL OR COALESCE(d.DepartmentName, e.DepartmentName) = @Department)
                    ORDER BY c.dateCreated ASC;";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@StartDate", startDate.Date);
                // Use an exclusive upper bound (end date + 1 day) so the
                // whole end day is included regardless of time-of-day values.
                command.Parameters.AddWithValue("@EndDateExclusive", endDate.Date.AddDays(1));
                command.Parameters.AddWithValue("@Department", (object)department ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new CheckInReportRow
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        DateCreated = Convert.ToDateTime(reader["dateCreated"]),
                        EmployeeName = reader["EmployeeName"] as string,
                        DepartmentName = reader["DepartmentName"] as string,
                        Gender = reader["Gender"] as string,
                        Ethnicity = reader["Ethnicity"] as string,
                        OccupationalLevel = reader["Occupational_Level"] as string,
                        Position = reader["Position"] as string,
                        GeoLocation = reader["GeoLocation"] as string
                    });
                }

            }

            return rows;
        }

        // Distinct department names for the report's filter dropdown —
        // resolved via the same Departments-table join as
        // GetCheckInReportData, so the dropdown shows real names ("PQA")
        // instead of raw numeric codes ("10") for employees whose
        // DepartmentName column stores a Departments.Id instead of text.
        // NOTE: intentionally NOT filtered to IsActive=1 - if an inactive
        // employee's department has real historical check-in data, that
        // department should still be selectable in the report's filter.
        public List<string> GetDepartmentNamesForReporting()
        {
            var departments = new List<string>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT DISTINCT COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName
                      FROM [dbo].[Employees] e
                      LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                      WHERE e.DepartmentName IS NOT NULL
                      ORDER BY DepartmentName ASC",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    departments.Add(reader["DepartmentName"].ToString());
                }
            }

            return departments;
        }




        public List<Department_2> GetDepartments_2()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT DISTINCT DepartmentName FROM Departments ORDER BY DepartmentName ASC", connection);
                var reader = command.ExecuteReader();

                var departments = new List<Department_2>();

                while (reader.Read())
                {
                    departments.Add(new Department_2 { DepartmentName = reader["DepartmentName"].ToString() });
                }

                return departments;
            }
        }


        public List<Employee_2> GetEmployees_2()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT DISTINCT Name FROM Employees WHERE IsActive = 1 ORDER BY Name ASC", connection);
                var reader = command.ExecuteReader();

                var employees = new List<Employee_2>();

                while (reader.Read())
                {
                    employees.Add(new Employee_2 { EmployeeName = reader["Name"].ToString() });
                }

                return employees;
            }
        }

        // NOTE: intentionally NOT filtered to IsActive=1 - "last check-in"
        // is inherently historical (and for someone who went inactive,
        // knowing when they last checked in is exactly the useful part).
        public Dictionary<string, DateTime> GetLastCheckInPerEmployee(string department)
        {
            var result = new Dictionary<string, DateTime>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    SELECT e.Name AS EmployeeName, MAX(c.dateCreated) AS LastCheckIn
                    FROM [dbo].[Employees] e
                    LEFT JOIN [dbo].[mst_dailyCheckIn_tbl] c ON c.Name = e.Id
                    WHERE (@Department IS NULL OR e.DepartmentName = @Department)
                    GROUP BY e.Name";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@Department", (object)department ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    string name = reader["EmployeeName"].ToString();
                    if (reader["LastCheckIn"] != DBNull.Value)
                    {
                        result[name] = Convert.ToDateTime(reader["LastCheckIn"]);
                    }
                    else
                    {
                        // Never checked in at all — represent as DateTime.MinValue
                        // so it sorts to the top of "most overdue".
                        result[name] = DateTime.MinValue;
                    }
                }
            }

            return result;
        }

        // Filtered to IsActive=1: this headcount is the denominator for
        // "Attendance Rate by Department" in the reports - someone marked
        // inactive shouldn't keep dragging that rate down forever.
        // Also resolves numeric DepartmentName codes via the Departments
        // table (same fix as GetCheckInReportData/GetDepartmentNamesForReporting)
        // - without this, headcount would be split into a separate,
        // wrongly-named bucket for anyone whose DepartmentName is a raw
        // code, silently undercounting the real department's headcount.
        public Dictionary<string, int> GetEmployeeHeadcountByDepartment()
        {
            var result = new Dictionary<string, int>();

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName, COUNT(*) AS Headcount
                      FROM [dbo].[Employees] e
                      LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
                      WHERE e.DepartmentName IS NOT NULL AND e.IsActive = 1
                      GROUP BY COALESCE(d.DepartmentName, e.DepartmentName)",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result[reader["DepartmentName"].ToString()] = Convert.ToInt32(reader["Headcount"]);
                }
            }

            return result;
        }


        public List<Employee> GetEmployees()
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT Name FROM Employees WHERE IsActive = 1 ORDER BY Name ASC", connection);
                var reader = command.ExecuteReader();

                var employees = new List<Employee>();

                while (reader.Read())
                {
                    employees.Add(new Employee { EmployeeName = reader["Name"].ToString() });
                }

                return employees;
            }
        }



        public List<Department> GetDepartmentsByTerm(string term)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand("SELECT DepartmentName FROM Departments WHERE DepartmentName LIKE @term ORDER BY DepartmentName ASC", connection);
                command.Parameters.AddWithValue("@term", "%" + term + "%");
                var reader = command.ExecuteReader();

                var departments = new List<Department>();

                while (reader.Read())
                {
                    departments.Add(new Department { DepartmentName = reader["DepartmentName"].ToString() });
                }

                return departments;
            }
        }

        // Filters by department when one is provided (the Registration
        // form's Employee autocomplete previously ignored department
        // entirely, showing every active employee regardless of what was
        // typed in the Department field). Uses the same Departments-table
        // resolution as the reports, since some Employees.DepartmentName
        // values store a raw numeric code instead of the department name.
        public List<Employee> GetEmployeesByTerm(string term, string department = null)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                string sql = @"
            SELECT TOP 5 e.Name
            FROM [dbo].[Employees] e
            LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id
            WHERE e.Name LIKE @term
              AND e.IsActive = 1
              AND (@Department IS NULL OR @Department = '' OR COALESCE(d.DepartmentName, e.DepartmentName) = @Department)
            ORDER BY e.Name ASC";
                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@term", "%" + term + "%");
                command.Parameters.AddWithValue("@Department", (object)department ?? DBNull.Value);
                var reader = command.ExecuteReader();

                var employees = new List<Employee>();
                while (reader.Read())
                {
                    employees.Add(new Employee { EmployeeName = reader["Name"].ToString() });
                }
                return employees;
            }
        }

        public int BulkInsertSchedules(List<ScheduleModel> rows)
        {
            var table = new DataTable();
            table.Columns.Add("HostLocation", typeof(string));
            table.Columns.Add("EmployeeId", typeof(int));
            table.Columns.Add("EmployeeNameRaw", typeof(string));
            table.Columns.Add("ScheduleDate", typeof(DateTime));
            table.Columns.Add("SeatSlot", typeof(int));
            table.Columns.Add("IsVacant", typeof(bool));
            table.Columns.Add("IsPublicHoliday", typeof(bool));
            table.Columns.Add("CreatedBy", typeof(string));

            foreach (var r in rows)
            {
                var dr = table.NewRow();
                dr["HostLocation"] = r.HostLocation;
                dr["EmployeeId"] = (object)r.EmployeeId ?? DBNull.Value;
                dr["EmployeeNameRaw"] = r.EmployeeNameRaw ?? "";
                dr["ScheduleDate"] = r.ScheduleDate;
                dr["SeatSlot"] = (object)r.SeatSlot ?? DBNull.Value;
                dr["IsVacant"] = r.IsVacant;
                dr["IsPublicHoliday"] = r.IsPublicHoliday;
                dr["CreatedBy"] = r.CreatedBy ?? "Import";
                table.Rows.Add(dr);
            }

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                using (var bulkCopy = new SqlBulkCopy(connection))
                {
                    bulkCopy.DestinationTableName = "dbo.Schedules";
                    bulkCopy.ColumnMappings.Add("HostLocation", "HostLocation");
                    bulkCopy.ColumnMappings.Add("EmployeeId", "EmployeeId");
                    bulkCopy.ColumnMappings.Add("EmployeeNameRaw", "EmployeeNameRaw");
                    bulkCopy.ColumnMappings.Add("ScheduleDate", "ScheduleDate");
                    bulkCopy.ColumnMappings.Add("SeatSlot", "SeatSlot");
                    bulkCopy.ColumnMappings.Add("IsVacant", "IsVacant");
                    bulkCopy.ColumnMappings.Add("IsPublicHoliday", "IsPublicHoliday");
                    bulkCopy.ColumnMappings.Add("CreatedBy", "CreatedBy");
                    bulkCopy.WriteToServer(table);
                }
            }
            return rows.Count;
        }

        // Best-effort case-insensitive name match against Employees.Name.
        // Returns null (unmatched) rather than guessing on a partial match.
        // Filtered to IsActive=1: a newly-imported schedule shouldn't
        // silently attach itself to someone who's been marked inactive -
        // they'll instead fall through to the "unmatched name" list, which
        // is the correct, visible outcome for a schedule importer to flag.
        public int? ResolveEmployeeIdByName(string name)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                var command = new SqlCommand(
                    "SELECT Id FROM [dbo].[Employees] WHERE LOWER(Name) = LOWER(@Name) AND IsActive = 1", connection);
                command.Parameters.AddWithValue("@Name", name);
                var result = command.ExecuteScalar();
                return result == null ? (int?)null : Convert.ToInt32(result);
            }
        }

        public List<ScheduleModel> GetScheduleForDate(DateTime date, string hostLocation = null)
        {
            var rows = new List<ScheduleModel>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                SELECT Id, HostLocation, EmployeeId, EmployeeNameRaw, ScheduleDate,
                       SeatSlot, IsVacant, IsPublicHoliday, CreatedAt, CreatedBy
                FROM [dbo].[Schedules]
                WHERE ScheduleDate = @Date
                  AND (@HostLocation IS NULL OR HostLocation = @HostLocation)
                ORDER BY HostLocation, SeatSlot;";
                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@Date", date.Date);
                command.Parameters.AddWithValue("@HostLocation", (object)hostLocation ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new ScheduleModel
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        HostLocation = reader["HostLocation"] as string,
                        EmployeeId = reader["EmployeeId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["EmployeeId"]),
                        EmployeeNameRaw = reader["EmployeeNameRaw"] as string,
                        ScheduleDate = Convert.ToDateTime(reader["ScheduleDate"]),
                        SeatSlot = reader["SeatSlot"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["SeatSlot"]),
                        IsVacant = Convert.ToBoolean(reader["IsVacant"]),
                        IsPublicHoliday = Convert.ToBoolean(reader["IsPublicHoliday"]),
                        CreatedAt = Convert.ToDateTime(reader["CreatedAt"]),
                        CreatedBy = reader["CreatedBy"] as string,
                    });
                }
            }
            return rows;
        }


        public List<string> GetDistinctHostLocations()
        {
            var result = new List<string>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT DISTINCT HostLocation FROM [dbo].[Schedules] WHERE HostLocation IS NOT NULL ORDER BY HostLocation ASC",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(reader["HostLocation"].ToString());
                }
            }
            return result;
        }

        // Filtered to IsActive=1: this is the "add employee to schedule"
        // picker - shouldn't be able to newly assign an inactive employee
        // to a seat going forward.
        public List<EmployeeOption> GetEmployeesForDropdown()
        {
            var result = new List<EmployeeOption>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand("SELECT Id, Name FROM [dbo].[Employees] WHERE IsActive = 1 ORDER BY Name ASC", connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new EmployeeOption
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        Name = reader["Name"].ToString()
                    });
                }
            }
            return result;
        }

        public List<ScheduleModel> GetScheduleForMonth(int year, int month, string hostLocation)
        {
            var rows = new List<ScheduleModel>();
            var startDate = new DateTime(year, month, 1);
            var endDateExclusive = startDate.AddMonths(1);

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                // De-duplicate: if a site's file was imported more than once, the same
                // HostLocation+Date+Seat can end up with several rows. Only the most
                // recently inserted row per seat/day is shown, so a re-import "wins"
                // instead of stacking duplicates on the calendar.
                string sql = @"
                    ;WITH Ranked AS (
                        SELECT *,
                               ROW_NUMBER() OVER (
                                   PARTITION BY HostLocation, ScheduleDate, SeatSlot
                                   ORDER BY Id DESC
                               ) AS rn
                        FROM [dbo].[Schedules]
                        WHERE ScheduleDate >= @StartDate AND ScheduleDate < @EndDateExclusive
                          AND (@HostLocation IS NULL OR HostLocation = @HostLocation)
                    )
                    SELECT Id, HostLocation, EmployeeId, EmployeeNameRaw, ScheduleDate,
                           SeatSlot, IsVacant, IsPublicHoliday, CreatedAt, CreatedBy
                    FROM Ranked
                    WHERE rn = 1
                    ORDER BY ScheduleDate, SeatSlot;";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@StartDate", startDate);
                command.Parameters.AddWithValue("@EndDateExclusive", endDateExclusive);
                command.Parameters.AddWithValue("@HostLocation", (object)hostLocation ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new ScheduleModel
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        HostLocation = reader["HostLocation"] as string,
                        EmployeeId = reader["EmployeeId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["EmployeeId"]),
                        EmployeeNameRaw = reader["EmployeeNameRaw"] as string,
                        ScheduleDate = Convert.ToDateTime(reader["ScheduleDate"]),
                        SeatSlot = reader["SeatSlot"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["SeatSlot"]),
                        IsVacant = Convert.ToBoolean(reader["IsVacant"]),
                        IsPublicHoliday = Convert.ToBoolean(reader["IsPublicHoliday"]),
                        CreatedAt = Convert.ToDateTime(reader["CreatedAt"]),
                        CreatedBy = reader["CreatedBy"] as string,
                    });
                }
            }
            return rows;
        }

        public ScheduleModel GetScheduleById(int id)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    SELECT Id, HostLocation, EmployeeId, EmployeeNameRaw, ScheduleDate,
                           SeatSlot, IsVacant, IsPublicHoliday, CreatedAt, CreatedBy
                    FROM [dbo].[Schedules]
                    WHERE Id = @Id;";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@Id", id);

                connection.Open();
                var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    return new ScheduleModel
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        HostLocation = reader["HostLocation"] as string,
                        EmployeeId = reader["EmployeeId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["EmployeeId"]),
                        EmployeeNameRaw = reader["EmployeeNameRaw"] as string,
                        ScheduleDate = Convert.ToDateTime(reader["ScheduleDate"]),
                        SeatSlot = reader["SeatSlot"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["SeatSlot"]),
                        IsVacant = Convert.ToBoolean(reader["IsVacant"]),
                        IsPublicHoliday = Convert.ToBoolean(reader["IsPublicHoliday"]),
                        CreatedAt = Convert.ToDateTime(reader["CreatedAt"]),
                        CreatedBy = reader["CreatedBy"] as string,
                    };
                }
                return null;
            }
        }

        public int InsertSchedule(ScheduleModel model)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    INSERT INTO [dbo].[Schedules]
                        (HostLocation, EmployeeId, EmployeeNameRaw, ScheduleDate, SeatSlot, IsVacant, IsPublicHoliday, CreatedAt, CreatedBy)
                    OUTPUT INSERTED.Id
                    VALUES
                        (@HostLocation, @EmployeeId, @EmployeeNameRaw, @ScheduleDate, @SeatSlot, @IsVacant, @IsPublicHoliday, GETDATE(), @CreatedBy);";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@HostLocation", model.HostLocation);
                command.Parameters.AddWithValue("@EmployeeId", (object)model.EmployeeId ?? DBNull.Value);
                command.Parameters.AddWithValue("@EmployeeNameRaw", model.EmployeeNameRaw ?? "");
                command.Parameters.AddWithValue("@ScheduleDate", model.ScheduleDate.Date);
                command.Parameters.AddWithValue("@SeatSlot", (object)model.SeatSlot ?? DBNull.Value);
                command.Parameters.AddWithValue("@IsVacant", model.IsVacant);
                command.Parameters.AddWithValue("@IsPublicHoliday", model.IsPublicHoliday);
                command.Parameters.AddWithValue("@CreatedBy", model.CreatedBy ?? "Admin");

                connection.Open();
                var newId = command.ExecuteScalar();
                return Convert.ToInt32(newId);
            }
        }

        public bool UpdateSchedule(ScheduleModel model)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    UPDATE [dbo].[Schedules]
                    SET HostLocation = @HostLocation,
                        EmployeeId = @EmployeeId,
                        EmployeeNameRaw = @EmployeeNameRaw,
                        ScheduleDate = @ScheduleDate,
                        SeatSlot = @SeatSlot,
                        IsVacant = @IsVacant,
                        IsPublicHoliday = @IsPublicHoliday
                    WHERE Id = @Id;";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@Id", model.Id);
                command.Parameters.AddWithValue("@HostLocation", model.HostLocation);
                command.Parameters.AddWithValue("@EmployeeId", (object)model.EmployeeId ?? DBNull.Value);
                command.Parameters.AddWithValue("@EmployeeNameRaw", model.EmployeeNameRaw ?? "");
                command.Parameters.AddWithValue("@ScheduleDate", model.ScheduleDate.Date);
                command.Parameters.AddWithValue("@SeatSlot", (object)model.SeatSlot ?? DBNull.Value);
                command.Parameters.AddWithValue("@IsVacant", model.IsVacant);
                command.Parameters.AddWithValue("@IsPublicHoliday", model.IsPublicHoliday);

                connection.Open();
                int affected = command.ExecuteNonQuery();
                return affected > 0;
            }
        }

        public bool DeleteSchedule(int id)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand("DELETE FROM [dbo].[Schedules] WHERE Id = @Id;", connection);
                command.Parameters.AddWithValue("@Id", id);

                connection.Open();
                int affected = command.ExecuteNonQuery();
                return affected > 0;
            }
        }


        // Same de-duplication logic as GetScheduleForMonth, but takes an
        // arbitrary date range — FullCalendar's month view actually spans
        // parts of the previous/next month too, so it asks for a range,
        // not a clean calendar month.
        public List<ScheduleModel> GetScheduleForDateRange(DateTime start, DateTime end, string hostLocation)
        {
            var rows = new List<ScheduleModel>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                string sql = @"
                    ;WITH Ranked AS (
                        SELECT *,
                               ROW_NUMBER() OVER (
                                   PARTITION BY HostLocation, ScheduleDate, SeatSlot
                                   ORDER BY Id DESC
                               ) AS rn
                        FROM [dbo].[Schedules]
                        WHERE ScheduleDate >= @StartDate AND ScheduleDate < @EndDate
                          AND (@HostLocation IS NULL OR HostLocation = @HostLocation)
                    )
                    SELECT Id, HostLocation, EmployeeId, EmployeeNameRaw, ScheduleDate,
                           SeatSlot, IsVacant, IsPublicHoliday, CreatedAt, CreatedBy
                    FROM Ranked
                    WHERE rn = 1
                    ORDER BY ScheduleDate, SeatSlot;";

                var command = new SqlCommand(sql, connection);
                command.Parameters.AddWithValue("@StartDate", start.Date);
                command.Parameters.AddWithValue("@EndDate", end.Date);
                command.Parameters.AddWithValue("@HostLocation", (object)hostLocation ?? DBNull.Value);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    rows.Add(new ScheduleModel
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        HostLocation = reader["HostLocation"] as string,
                        EmployeeId = reader["EmployeeId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["EmployeeId"]),
                        EmployeeNameRaw = reader["EmployeeNameRaw"] as string,
                        ScheduleDate = Convert.ToDateTime(reader["ScheduleDate"]),
                        SeatSlot = reader["SeatSlot"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["SeatSlot"]),
                        IsVacant = Convert.ToBoolean(reader["IsVacant"]),
                        IsPublicHoliday = Convert.ToBoolean(reader["IsPublicHoliday"]),
                        CreatedAt = Convert.ToDateTime(reader["CreatedAt"]),
                        CreatedBy = reader["CreatedBy"] as string,
                    });
                }
            }
            return rows;
        }

        // Picks the next free seat number for a site+day so two people
        // dropped on the same day never collide with each other (and never
        // collide with the null-seat de-dup logic above — a NULL SeatSlot
        // would make every drag-dropped entry on the same day look like
        // "the same seat" to the ranking query, silently hiding all but one).
        public int GetNextAvailableSeatSlot(string hostLocation, DateTime date)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT ISNULL(MAX(SeatSlot), 0) + 1 FROM [dbo].[Schedules] WHERE HostLocation = @HostLocation AND ScheduleDate = @Date",
                    connection);
                command.Parameters.AddWithValue("@HostLocation", hostLocation);
                command.Parameters.AddWithValue("@Date", date.Date);

                connection.Open();
                var result = command.ExecuteScalar();
                return (result == null || result == DBNull.Value) ? 1 : Convert.ToInt32(result);
            }
        }

        // Employees who've actually appeared in Schedules for this site —
        // not the full global Employees table. Keeps the "add employee"
        // picker scoped to people who plausibly belong at this location.
        // Filtered to IsActive=1 as well: no reason to offer re-assigning
        // an inactive employee to a new seat.
        public List<EmployeeOption> GetEmployeesForHostLocation(string hostLocation)
        {
            var result = new List<EmployeeOption>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT DISTINCT e.Id, e.Name
                      FROM [dbo].[Schedules] s
                      JOIN [dbo].[Employees] e ON e.Id = s.EmployeeId
                      WHERE s.HostLocation = @HostLocation AND s.EmployeeId IS NOT NULL AND e.IsActive = 1
                      ORDER BY e.Name ASC",
                    connection);
                command.Parameters.AddWithValue("@HostLocation", hostLocation);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new EmployeeOption
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        Name = reader["Name"].ToString()
                    });
                }
            }
            return result;
        }

        public string GetAdminPasswordHash(string username)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT PasswordHash FROM [dbo].[Admins] WHERE Username = @Username",
                    connection);
                command.Parameters.AddWithValue("@Username", username);

                connection.Open();
                var result = command.ExecuteScalar();
                return (result == null || result == DBNull.Value) ? null : result.ToString();
            }
        }

        public bool AdminUsernameExists(string username)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT COUNT(1) FROM [dbo].[Admins] WHERE Username = @Username",
                    connection);
                command.Parameters.AddWithValue("@Username", username);

                connection.Open();
                return Convert.ToInt32(command.ExecuteScalar()) > 0;
            }
        }

        // ---- Role-based report access (needs SQL/001_role_based_access.sql) ----

        // True once SQL/005_manager_own_access.sql has added
        // Admins.CustomAccess and Admins.SeesAllDepartments. Until then the
        // code works exactly as before (no per-person access), so sign-in
        // never breaks if the app is deployed before the script is run.
        private static volatile bool _accessColumnsFound;

        private bool HasAccessColumns(SqlConnection openConnection, SqlTransaction tx = null)
        {
            if (_accessColumnsFound) return true;
            var check = new SqlCommand(
                "SELECT CASE WHEN COL_LENGTH('dbo.Admins','CustomAccess') IS NOT NULL AND COL_LENGTH('dbo.Admins','SeesAllDepartments') IS NOT NULL THEN 1 ELSE 0 END",
                openConnection, tx);
            bool found = Convert.ToInt32(check.ExecuteScalar()) == 1;
            if (found) _accessColumnsFound = true;
            return found;
        }

        // A user's role plus the departments they may report on, or null if
        // the username isn't in dbo.Admins. Department names come from the
        // Departments table, matching what the reports show.
        //
        // What a user sees (needs SQL/003_department_access_matrix.sql):
        //   Admin, Executive - everything.
        //   Manager - by default, whatever the access matrix
        //             (dbo.DepartmentViewMatrix) gives their home department,
        //             e.g. CFO's Office -> Finance + CFO's Office, HR -> all.
        //             With no matrix rows for their department they see just
        //             their own. Plus any extra departments ticked for them.
        //             With their OWN access (Admins.CustomAccess = 1, SQL/005)
        //             the matrix is ignored: they see all departments
        //             (SeesAllDepartments = 1) or exactly the ticked ones
        //             (their own department if none are ticked).
        //   LLC     - only the departments ticked for them.
        public AdminAccess GetAdminAccess(string username)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                bool hasAccessColumns = HasAccessColumns(connection);

                var userCommand = new SqlCommand(
                    @"SELECT a.Role, a.HomeDepartmentId, hd.DepartmentName AS HomeDepartmentName"
                    + (hasAccessColumns ? ", a.CustomAccess, a.SeesAllDepartments" : ", CAST(0 AS BIT) AS CustomAccess, CAST(0 AS BIT) AS SeesAllDepartments")
                    + @" FROM [dbo].[Admins] a
                      LEFT JOIN [dbo].[Departments] hd ON hd.Id = a.HomeDepartmentId
                      WHERE a.Username = @Username",
                    connection);
                userCommand.Parameters.AddWithValue("@Username", username);

                string role = null;
                int? homeDepartmentId = null;
                string homeDepartmentName = null;
                bool customAccess = false;
                bool seesAll = false;
                using (var reader = userCommand.ExecuteReader())
                {
                    if (!reader.Read()) return null;
                    role = reader["Role"] == DBNull.Value ? null : AppRoles.Normalize(reader["Role"].ToString().Trim());
                    homeDepartmentId = reader["HomeDepartmentId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["HomeDepartmentId"]);
                    homeDepartmentName = reader["HomeDepartmentName"] as string;
                    customAccess = reader["CustomAccess"] != DBNull.Value && Convert.ToBoolean(reader["CustomAccess"]);
                    seesAll = reader["SeesAllDepartments"] != DBNull.Value && Convert.ToBoolean(reader["SeesAllDepartments"]);
                }

                var access = new AdminAccess
                {
                    Username = username,
                    // An unrecognised or empty role gets no access at all.
                    Role = role,
                    HomeDepartmentName = homeDepartmentName,
                    Departments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                };

                // Departments ticked for this user (LLC, a Manager's own
                // access list, or extras on top of a Manager's matrix row).
                var deptCommand = new SqlCommand(
                    @"SELECT d.DepartmentName
                      FROM [dbo].[AdminDepartmentScope] s
                      JOIN [dbo].[Departments] d ON d.Id = s.DepartmentId
                      WHERE s.Username = @Username",
                    connection);
                deptCommand.Parameters.AddWithValue("@Username", username);
                using (var reader = deptCommand.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader["DepartmentName"] != DBNull.Value)
                            access.Departments.Add(reader["DepartmentName"].ToString().Trim());
                    }
                }

                if (AppRoles.UsesDepartmentAccess(role) && customAccess)
                {
                    // Their own access list replaces the matrix.
                    if (seesAll)
                        access.AllDepartments = true;
                    else if (access.Departments.Count == 0 && !string.IsNullOrWhiteSpace(homeDepartmentName))
                        access.Departments.Add(homeDepartmentName.Trim());
                }
                else if (AppRoles.UsesDepartmentAccess(role) && homeDepartmentId.HasValue)
                {
                    // Department default: the access matrix for their home department.
                    var matrixCommand = new SqlCommand(
                        @"SELECT m.VisibleDepartmentId, d.DepartmentName
                          FROM [dbo].[DepartmentViewMatrix] m
                          LEFT JOIN [dbo].[Departments] d ON d.Id = m.VisibleDepartmentId
                          WHERE m.DepartmentId = @DepartmentId",
                        connection);
                    matrixCommand.Parameters.AddWithValue("@DepartmentId", homeDepartmentId.Value);
                    bool anyMatrixRow = false;
                    using (var reader = matrixCommand.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            anyMatrixRow = true;
                            if (reader["VisibleDepartmentId"] == DBNull.Value)
                                access.AllDepartments = true; // matrix says "All"
                            else if (reader["DepartmentName"] != DBNull.Value)
                                access.Departments.Add(reader["DepartmentName"].ToString().Trim());
                        }
                    }

                    if (!anyMatrixRow && !string.IsNullOrWhiteSpace(homeDepartmentName))
                        access.Departments.Add(homeDepartmentName.Trim());
                }

                return access;
            }
        }

        // ---- User management (Account/Users) ----

        public List<AdminUserRow> GetAdminUsers()
        {
            var users = new Dictionary<string, AdminUserRow>(StringComparer.OrdinalIgnoreCase);
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                bool hasAccessColumns = HasAccessColumns(connection);
                var command = new SqlCommand(
                    @"SELECT a.Username, a.Role, a.HomeDepartmentId, hd.DepartmentName AS HomeDepartmentName,
                             a.EmployeeId, e.Name AS EmployeeName"
                    + (hasAccessColumns ? ", a.CustomAccess, a.SeesAllDepartments" : ", CAST(0 AS BIT) AS CustomAccess, CAST(0 AS BIT) AS SeesAllDepartments")
                    + @" FROM [dbo].[Admins] a
                      LEFT JOIN [dbo].[Departments] hd ON hd.Id = a.HomeDepartmentId
                      LEFT JOIN [dbo].[Employees] e ON e.Id = a.EmployeeId
                      ORDER BY a.Username",
                    connection);
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var row = new AdminUserRow
                        {
                            Username = reader["Username"].ToString(),
                            Role = reader["Role"] == DBNull.Value ? null : reader["Role"].ToString(),
                            HomeDepartmentId = reader["HomeDepartmentId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["HomeDepartmentId"]),
                            HomeDepartmentName = reader["HomeDepartmentName"] as string,
                            EmployeeId = reader["EmployeeId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["EmployeeId"]),
                            EmployeeName = reader["EmployeeName"] as string,
                            CustomAccess = reader["CustomAccess"] != DBNull.Value && Convert.ToBoolean(reader["CustomAccess"]),
                            SeesAllDepartments = reader["SeesAllDepartments"] != DBNull.Value && Convert.ToBoolean(reader["SeesAllDepartments"])
                        };
                        users[row.Username] = row;
                    }
                }

                var scope = new SqlCommand(
                    @"SELECT s.Username, s.DepartmentId, d.DepartmentName
                      FROM [dbo].[AdminDepartmentScope] s
                      JOIN [dbo].[Departments] d ON d.Id = s.DepartmentId
                      ORDER BY d.DepartmentName",
                    connection);
                using (var reader = scope.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        AdminUserRow row;
                        if (users.TryGetValue(reader["Username"].ToString(), out row))
                        {
                            row.ExtraDepartmentIds.Add(Convert.ToInt32(reader["DepartmentId"]));
                            row.ExtraDepartmentNames.Add(reader["DepartmentName"].ToString());
                        }
                    }
                }
            }
            return users.Values.OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public AdminUserRow GetAdminUser(string username)
        {
            return GetAdminUsers().FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        }

        public int CountAdminsWithRole(string role)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand("SELECT COUNT(1) FROM [dbo].[Admins] WHERE Role = @Role", connection);
                command.Parameters.AddWithValue("@Role", role);
                connection.Open();
                return Convert.ToInt32(command.ExecuteScalar());
            }
        }

        // Role, home department and ticked departments, in one transaction.
        // customAccess / seesAll (SQL/005): null leaves them as they are.
        public void UpdateAdminUser(string username, string role, int? homeDepartmentId, IEnumerable<int> extraDepartmentIds, int? employeeId,
            bool? customAccess = null, bool? seesAll = null)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                bool hasAccessColumns = HasAccessColumns(connection);
                using (var tx = connection.BeginTransaction())
                {
                    var update = new SqlCommand(
                        "UPDATE [dbo].[Admins] SET Role = @Role, HomeDepartmentId = @Home, EmployeeId = @EmployeeId WHERE Username = @Username",
                        connection, tx);
                    update.Parameters.AddWithValue("@Role", role);
                    update.Parameters.AddWithValue("@Home", (object)homeDepartmentId ?? DBNull.Value);
                    update.Parameters.AddWithValue("@EmployeeId", (object)employeeId ?? DBNull.Value);
                    update.Parameters.AddWithValue("@Username", username);
                    update.ExecuteNonQuery();

                    if (hasAccessColumns && (customAccess.HasValue || seesAll.HasValue))
                    {
                        var flags = new SqlCommand(
                            @"UPDATE [dbo].[Admins]
                              SET CustomAccess = COALESCE(@Custom, CustomAccess),
                                  SeesAllDepartments = COALESCE(@SeesAll, SeesAllDepartments)
                              WHERE Username = @Username",
                            connection, tx);
                        flags.Parameters.Add("@Custom", SqlDbType.Bit).Value = customAccess.HasValue ? (object)customAccess.Value : DBNull.Value;
                        flags.Parameters.Add("@SeesAll", SqlDbType.Bit).Value = seesAll.HasValue ? (object)seesAll.Value : DBNull.Value;
                        flags.Parameters.AddWithValue("@Username", username);
                        flags.ExecuteNonQuery();
                    }

                    ReplaceDepartmentScope(connection, tx, username, extraDepartmentIds);
                    tx.Commit();
                }
            }
        }

        // One Manager's access: their department's default (customAccess =
        // false, which also clears any ticked departments), or their own
        // list - all departments, or exactly the ticked ones.
        // Needs SQL/005_manager_own_access.sql; returns false without it.
        public bool SaveManagerAccess(string username, bool customAccess, bool seesAll, IEnumerable<int> departmentIds)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                if (!HasAccessColumns(connection)) return false;
                using (var tx = connection.BeginTransaction())
                {
                    var flags = new SqlCommand(
                        "UPDATE [dbo].[Admins] SET CustomAccess = @Custom, SeesAllDepartments = @SeesAll WHERE Username = @Username",
                        connection, tx);
                    flags.Parameters.Add("@Custom", SqlDbType.Bit).Value = customAccess;
                    flags.Parameters.Add("@SeesAll", SqlDbType.Bit).Value = customAccess && seesAll;
                    flags.Parameters.AddWithValue("@Username", username);
                    flags.ExecuteNonQuery();

                    ReplaceDepartmentScope(connection, tx, username,
                        customAccess && !seesAll ? departmentIds : Enumerable.Empty<int>());
                    tx.Commit();
                }
            }
            return true;
        }

        private static void ReplaceDepartmentScope(SqlConnection connection, SqlTransaction tx, string username, IEnumerable<int> departmentIds)
        {
            var clear = new SqlCommand("DELETE FROM [dbo].[AdminDepartmentScope] WHERE Username = @Username", connection, tx);
            clear.Parameters.AddWithValue("@Username", username);
            clear.ExecuteNonQuery();

            foreach (int departmentId in (departmentIds ?? Enumerable.Empty<int>()).Distinct())
            {
                var insert = new SqlCommand(
                    "INSERT INTO [dbo].[AdminDepartmentScope] (Username, DepartmentId) VALUES (@Username, @DepartmentId)",
                    connection, tx);
                insert.Parameters.AddWithValue("@Username", username);
                insert.Parameters.AddWithValue("@DepartmentId", departmentId);
                insert.ExecuteNonQuery();
            }
        }

        public void SetAdminPassword(string username, string passwordHash)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "UPDATE [dbo].[Admins] SET PasswordHash = @Hash WHERE Username = @Username",
                    connection);
                command.Parameters.AddWithValue("@Hash", passwordHash);
                command.Parameters.AddWithValue("@Username", username);
                connection.Open();
                command.ExecuteNonQuery();
            }
        }

        public void DeleteAdminUser(string username)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                using (var tx = connection.BeginTransaction())
                {
                    var scope = new SqlCommand("DELETE FROM [dbo].[AdminDepartmentScope] WHERE Username = @Username", connection, tx);
                    scope.Parameters.AddWithValue("@Username", username);
                    scope.ExecuteNonQuery();

                    var admin = new SqlCommand("DELETE FROM [dbo].[Admins] WHERE Username = @Username", connection, tx);
                    admin.Parameters.AddWithValue("@Username", username);
                    admin.ExecuteNonQuery();

                    tx.Commit();
                }
            }
        }

        // Active employees for the "pick a person" lists (Create User and
        // the matrix's Add manager). The Employees table has some people
        // twice (duplicate records); each name is listed once, using the
        // lowest Id. DepartmentId is their department resolved to
        // dbo.Departments (numeric codes and names both handled), or null.
        public List<EmployeePickRow> GetEmployeesForPicker()
        {
            var result = new List<EmployeePickRow>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"WITH emp AS (
                          SELECT e.Id, LTRIM(RTRIM(e.Name)) AS Name,
                                 COALESCE(code.Id, byName.Id) AS DepartmentId,
                                 COALESCE(code.DepartmentName, byName.DepartmentName, e.DepartmentName) AS DepartmentName,
                                 ROW_NUMBER() OVER (PARTITION BY LTRIM(RTRIM(e.Name)) ORDER BY e.Id) AS rn
                          FROM [dbo].[Employees] e
                          LEFT JOIN [dbo].[Departments] code ON TRY_CAST(e.DepartmentName AS INT) = code.Id
                          LEFT JOIN [dbo].[Departments] byName ON TRY_CAST(e.DepartmentName AS INT) IS NULL
                                                               AND byName.DepartmentName = LTRIM(RTRIM(e.DepartmentName))
                          WHERE e.IsActive = 1 AND e.Name IS NOT NULL AND LTRIM(RTRIM(e.Name)) <> ''
                      )
                      SELECT Id, Name, DepartmentId, DepartmentName FROM emp WHERE rn = 1 ORDER BY Name",
                    connection);
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(new EmployeePickRow
                        {
                            Id = Convert.ToInt32(reader["Id"]),
                            Name = reader["Name"].ToString(),
                            DepartmentId = reader["DepartmentId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["DepartmentId"]),
                            DepartmentName = reader["DepartmentName"] as string
                        });
                    }
                }
            }
            return result;
        }

        // The department access matrix: one row for EVERY department in
        // dbo.Departments, with what a Manager there can see. Departments
        // with no rules yet come back with HasRules = false (they see only
        // their own department).
        public List<DepartmentViewRow> GetDepartmentViewMatrix()
        {
            var rows = new Dictionary<int, DepartmentViewRow>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();

                var departments = new SqlCommand(
                    "SELECT Id, DepartmentName FROM [dbo].[Departments] ORDER BY DepartmentName",
                    connection);
                using (var reader = departments.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        int id = Convert.ToInt32(reader["Id"]);
                        rows[id] = new DepartmentViewRow { DepartmentId = id, DepartmentName = reader["DepartmentName"].ToString() };
                    }
                }

                var matrix = new SqlCommand(
                    @"SELECT m.DepartmentId, m.VisibleDepartmentId, vis.DepartmentName AS VisibleName
                      FROM [dbo].[DepartmentViewMatrix] m
                      LEFT JOIN [dbo].[Departments] vis ON vis.Id = m.VisibleDepartmentId
                      ORDER BY vis.DepartmentName",
                    connection);
                using (var reader = matrix.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        DepartmentViewRow row;
                        if (!rows.TryGetValue(Convert.ToInt32(reader["DepartmentId"]), out row)) continue;
                        row.HasRules = true;
                        if (reader["VisibleDepartmentId"] == DBNull.Value)
                        {
                            row.SeesAll = true;
                        }
                        else if (reader["VisibleName"] != DBNull.Value)
                        {
                            row.VisibleDepartmentIds.Add(Convert.ToInt32(reader["VisibleDepartmentId"]));
                            row.VisibleDepartments.Add(reader["VisibleName"].ToString());
                        }
                    }
                }
            }
            return rows.Values.OrderBy(r => r.DepartmentName).ToList();
        }

        // Replaces one department's row of the matrix. seesAll stores the
        // single "All departments" rule; otherwise one rule per ticked
        // department. Nothing ticked clears the rules, so a Manager there
        // falls back to seeing only their own department.
        public void SaveDepartmentAccess(int departmentId, bool seesAll, IEnumerable<int> visibleDepartmentIds)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                using (var tx = connection.BeginTransaction())
                {
                    var clear = new SqlCommand("DELETE FROM [dbo].[DepartmentViewMatrix] WHERE DepartmentId = @DepartmentId", connection, tx);
                    clear.Parameters.AddWithValue("@DepartmentId", departmentId);
                    clear.ExecuteNonQuery();

                    var ids = seesAll
                        ? new List<int?> { null }
                        : (visibleDepartmentIds ?? Enumerable.Empty<int>()).Distinct().Select(id => (int?)id).ToList();

                    foreach (var visibleId in ids)
                    {
                        var insert = new SqlCommand(
                            "INSERT INTO [dbo].[DepartmentViewMatrix] (DepartmentId, VisibleDepartmentId) VALUES (@DepartmentId, @VisibleId)",
                            connection, tx);
                        insert.Parameters.AddWithValue("@DepartmentId", departmentId);
                        insert.Parameters.AddWithValue("@VisibleId", (object)visibleId ?? DBNull.Value);
                        insert.ExecuteNonQuery();
                    }

                    tx.Commit();
                }
            }
        }

        // Every department with its Id, for the role/department picker on
        // Account/CreateAdmin.
        public List<KeyValuePair<int, string>> GetDepartmentIdNames()
        {
            var result = new List<KeyValuePair<int, string>>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "SELECT Id, DepartmentName FROM [dbo].[Departments] ORDER BY DepartmentName ASC",
                    connection);
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result.Add(new KeyValuePair<int, string>(
                            Convert.ToInt32(reader["Id"]), reader["DepartmentName"].ToString()));
                    }
                }
            }
            return result;
        }

        // Creates a user with a role and (for LLC/Manager) their departments,
        // in one transaction so a half-created user can't be left behind.
        public void InsertAdmin(string username, string passwordHash, string role, int? homeDepartmentId, IEnumerable<int> departmentIds, int? employeeId)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                connection.Open();
                using (var tx = connection.BeginTransaction())
                {
                    var command = new SqlCommand(
                        "INSERT INTO [dbo].[Admins] (Username, PasswordHash, Role, HomeDepartmentId, EmployeeId) VALUES (@Username, @PasswordHash, @Role, @Home, @EmployeeId)",
                        connection, tx);
                    command.Parameters.AddWithValue("@EmployeeId", (object)employeeId ?? DBNull.Value);
                    command.Parameters.AddWithValue("@Username", username);
                    command.Parameters.AddWithValue("@PasswordHash", passwordHash);
                    command.Parameters.AddWithValue("@Role", role);
                    command.Parameters.AddWithValue("@Home", (object)homeDepartmentId ?? DBNull.Value);
                    command.ExecuteNonQuery();

                    foreach (int departmentId in (departmentIds ?? Enumerable.Empty<int>()).Distinct())
                    {
                        var scope = new SqlCommand(
                            "INSERT INTO [dbo].[AdminDepartmentScope] (Username, DepartmentId) VALUES (@Username, @DepartmentId)",
                            connection, tx);
                        scope.Parameters.AddWithValue("@Username", username);
                        scope.Parameters.AddWithValue("@DepartmentId", departmentId);
                        scope.ExecuteNonQuery();
                    }

                    tx.Commit();
                }
            }
        }

        // Employee Id -> reporting department name (numeric codes resolved
        // via Departments), used to check a user may see one employee's
        // history and to scope the staff directory.
        public Dictionary<int, string> GetEmployeeReportingDepartments()
        {
            var result = new Dictionary<int, string>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT e.Id, COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName
                      FROM [dbo].[Employees] e
                      LEFT JOIN [dbo].[Departments] d ON TRY_CAST(e.DepartmentName AS INT) = d.Id",
                    connection);
                connection.Open();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result[Convert.ToInt32(reader["Id"])] = reader["DepartmentName"] as string;
                    }
                }
            }
            return result;
        }

        // Logs an application-layer error (e.g. an unhandled exception
        // caught in a controller) into the same ErrorLog table the
        // mst_spCheckInEmployee stored procedure already writes to - so
        // there's one place to check regardless of whether an error came
        // from application code or from inside a stored procedure.
        // is_valid = -99 distinguishes these from the stored procedure's
        // own codes (0, -1, -2, -3) so they're easy to tell apart when
        // browsing the table.
        //
        // actioned_user is an int column (Employees.Id) - the same reason
        // mst_spCheckInEmployee itself used to crash on unmatched names.
        // actionedUserName is resolved to a real employee Id where
        // possible; 0 is used as a placeholder "Unknown" employee Id when
        // it can't be resolved (e.g. someone typed garbage into the
        // Employee field), rather than trying to insert the raw name text
        // into an int column. The actual typed name is preserved in the
        // logged message either way, so nothing is lost.
        public void LogApplicationError(string appErrorMessage, string exceptionDetails, string actionedUserName)
        {
            DateTime sastNow;
            try
            {
                var sastZone = TimeZoneInfo.FindSystemTimeZoneById("South Africa Standard Time");
                sastNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, sastZone);
            }
            catch (TimeZoneNotFoundException)
            {
                sastNow = DateTime.UtcNow.AddHours(2);
            }

            int? employeeId = ResolveEmployeeIdByName(actionedUserName);
            int actionedUserId = employeeId ?? 0;

            string fullAppErrorMessage = employeeId.HasValue
                ? appErrorMessage
                : appErrorMessage + " (submitted name: " + (actionedUserName ?? "none") + ")";

            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"INSERT INTO [dbo].[ErrorLog] ([sys_err_desc],[sys_err_severity],[sys_err_state],[app_err_desc],[date_created],[actioned_user],[is_valid])
                      VALUES (@SysErrDesc, NULL, NULL, @AppErrDesc, @DateCreated, @ActionedUser, -99)",
                    connection);
                command.Parameters.AddWithValue("@SysErrDesc", (object)exceptionDetails ?? DBNull.Value);
                command.Parameters.AddWithValue("@AppErrDesc", fullAppErrorMessage);
                command.Parameters.AddWithValue("@DateCreated", sastNow);
                command.Parameters.AddWithValue("@ActionedUser", actionedUserId);

                connection.Open();
                command.ExecuteNonQuery();
            }
        }

        public List<EmployeeDetail> GetAllEmployeesDetailed()
        {
            var result = new List<EmployeeDetail>();
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"SELECT Id, Name, DepartmentName, IsActive, Gender, Ethnicity, Occupational_Level, Position
              FROM [dbo].[Employees]
              ORDER BY Name ASC",
                    connection);

                connection.Open();
                var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    result.Add(new EmployeeDetail
                    {
                        Id = Convert.ToInt32(reader["Id"]),
                        Name = reader["Name"] as string,
                        DepartmentName = reader["DepartmentName"] as string,
                        IsActive = reader["IsActive"] != DBNull.Value && Convert.ToBoolean(reader["IsActive"]),
                        Gender = reader["Gender"] as string,
                        Ethnicity = reader["Ethnicity"] as string,
                        OccupationalLevel = reader["Occupational_Level"] as string,
                        Position = reader["Position"] as string
                    });
                }
            }
            return result;
        }

        public int InsertEmployee(string name, string departmentName, string gender, string ethnicity, string occupationalLevel, string position)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"INSERT INTO [dbo].[Employees] (Name, DepartmentName, IsActive, Gender, Ethnicity, Occupational_Level, Position)
              OUTPUT INSERTED.Id
              VALUES (@Name, @DepartmentName, 1, @Gender, @Ethnicity, @OccupationalLevel, @Position)",
                    connection);
                command.Parameters.AddWithValue("@Name", name);
                command.Parameters.AddWithValue("@DepartmentName", (object)departmentName ?? DBNull.Value);
                command.Parameters.AddWithValue("@Gender", (object)gender ?? DBNull.Value);
                command.Parameters.AddWithValue("@Ethnicity", (object)ethnicity ?? DBNull.Value);
                command.Parameters.AddWithValue("@OccupationalLevel", (object)occupationalLevel ?? DBNull.Value);
                command.Parameters.AddWithValue("@Position", (object)position ?? DBNull.Value);

                connection.Open();
                var newId = command.ExecuteScalar();
                return Convert.ToInt32(newId);
            }
        }

        public bool UpdateEmployee(int id, string name, string departmentName, string gender, string ethnicity, string occupationalLevel, string position)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"UPDATE [dbo].[Employees]
              SET Name = @Name, DepartmentName = @DepartmentName, Gender = @Gender,
                  Ethnicity = @Ethnicity, Occupational_Level = @OccupationalLevel, Position = @Position
              WHERE Id = @Id",
                    connection);
                command.Parameters.AddWithValue("@Id", id);
                command.Parameters.AddWithValue("@Name", name);
                command.Parameters.AddWithValue("@DepartmentName", (object)departmentName ?? DBNull.Value);
                command.Parameters.AddWithValue("@Gender", (object)gender ?? DBNull.Value);
                command.Parameters.AddWithValue("@Ethnicity", (object)ethnicity ?? DBNull.Value);
                command.Parameters.AddWithValue("@OccupationalLevel", (object)occupationalLevel ?? DBNull.Value);
                command.Parameters.AddWithValue("@Position", (object)position ?? DBNull.Value);

                connection.Open();
                return command.ExecuteNonQuery() > 0;
            }
        }

        public bool SetEmployeeActive(int id, bool isActive)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    "UPDATE [dbo].[Employees] SET IsActive = @IsActive WHERE Id = @Id",
                    connection);
                command.Parameters.AddWithValue("@Id", id);
                command.Parameters.AddWithValue("@IsActive", isActive);

                connection.Open();
                return command.ExecuteNonQuery() > 0;
            }
        }

        // ============================================================
        // NEW METHODS - Site Management (mst_Sites CRUD)
        // ============================================================
        // Add these inside the existing `dal` class in Data_Access_Layer/dal.cs,
        // near the existing GetSites() method. Reuses the existing SiteInfo model
        // (already used by GetSites()) - no new model needed.

        public int InsertSite(string siteName, double latitude, double longitude, int radiusMeters)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"INSERT INTO [dbo].[mst_Sites] (SiteName, Latitude, Longitude, RadiusMeters)
              OUTPUT INSERTED.Id
              VALUES (@SiteName, @Latitude, @Longitude, @RadiusMeters)",
                    connection);
                command.Parameters.AddWithValue("@SiteName", siteName);
                command.Parameters.AddWithValue("@Latitude", latitude);
                command.Parameters.AddWithValue("@Longitude", longitude);
                command.Parameters.AddWithValue("@RadiusMeters", radiusMeters);

                connection.Open();
                var newId = command.ExecuteScalar();
                return Convert.ToInt32(newId);
            }
        }

        public bool UpdateSite(int id, string siteName, double latitude, double longitude, int radiusMeters)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand(
                    @"UPDATE [dbo].[mst_Sites]
              SET SiteName = @SiteName, Latitude = @Latitude, Longitude = @Longitude, RadiusMeters = @RadiusMeters
              WHERE Id = @Id",
                    connection);
                command.Parameters.AddWithValue("@Id", id);
                command.Parameters.AddWithValue("@SiteName", siteName);
                command.Parameters.AddWithValue("@Latitude", latitude);
                command.Parameters.AddWithValue("@Longitude", longitude);
                command.Parameters.AddWithValue("@RadiusMeters", radiusMeters);

                connection.Open();
                return command.ExecuteNonQuery() > 0;
            }
        }

        public bool DeleteSite(int id)
        {
            using (SqlConnection connection = new SqlConnection(_connectionString))
            {
                var command = new SqlCommand("DELETE FROM [dbo].[mst_Sites] WHERE Id = @Id", connection);
                command.Parameters.AddWithValue("@Id", id);

                connection.Open();
                return command.ExecuteNonQuery() > 0;
            }
        }

        // GetSites() returned by Id in your existing dal.cs doesn't currently
        // expose the row Id back to callers (SiteInfo as shown earlier only has
        // SiteName/Latitude/Longitude/RadiusMeters). Update BOTH the SiteInfo
        // model and GetSites() itself as follows, since the Settings grid needs
        // a row Id to edit/delete a specific site:
        //
        // 1) In Models/SiteInfo.cs, add:
        //        public int Id { get; set; }
        //
        // 2) Replace the existing GetSites() method in dal.cs with this version
        //    (adds Id to the SELECT and the object initializer - everything
        //    else about it is unchanged):
        //
        //    public List<SiteInfo> GetSites()
        //    {
        //        var sites = new List<SiteInfo>();
        //        using (SqlConnection connection = new SqlConnection(_connectionString))
        //        {
        //            var command = new SqlCommand(
        //                "SELECT Id, SiteName, Latitude, Longitude, RadiusMeters FROM [dbo].[mst_Sites]",
        //                connection);
        //
        //            connection.Open();
        //            var reader = command.ExecuteReader();
        //            while (reader.Read())
        //            {
        //                sites.Add(new SiteInfo
        //                {
        //                    Id = Convert.ToInt32(reader["Id"]),
        //                    SiteName = reader["SiteName"].ToString(),
        //                    Latitude = Convert.ToDouble(reader["Latitude"]),
        //                    Longitude = Convert.ToDouble(reader["Longitude"]),
        //                    RadiusMeters = Convert.ToInt32(reader["RadiusMeters"])
        //                });
        //            }
        //        }
        //        return sites;
        //    }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using System.Web;
using System.Web.Helpers;
using System.Web.Caching;
using System.Web.Mvc;
using FASSET.eCheckIn_v1.Data_Access_Layer;

namespace FASSET.eCheckIn_v1.Services
{
    // Who a logged-in user is for reporting purposes (decision D2):
    //   Admin     - ICT. Everything: reports for all departments, schedule
    //               edits, employee management, settings, managing users.
    //   Executive - CEO's office. Reports for every department, read-only.
    //   Manager   - Reports for what the department access matrix gives
    //               their home department (e.g. CFO -> Finance + CFO's
    //               Office, HR -> all), plus any extra ticked departments.
    //               A Manager can instead be given their OWN access list
    //               (Admins.CustomAccess = 1), which replaces the matrix
    //               for that one person - e.g. two Records Management
    //               managers who need to see different departments.
    //   Specialist - staff who need their department's reports but don't
    //               manage it (e.g. a specialist in Records Management).
    //               Sees exactly what a Manager in that department would
    //               (department default, or their own access), but isn't
    //               listed as a manager on the access matrix.
    //   LLC       - LLC members. Reports for the departments ticked for
    //               them in dbo.AdminDepartmentScope, read-only.
    //
    // Department scoping is enforced on the SERVER (ReportsController,
    // EmployeesController) - hiding links in the UI is only cosmetic.
    public static class AppRoles
    {
        public const string Admin = "Admin";
        public const string Executive = "Executive";
        public const string Llc = "LLC";
        public const string Manager = "Manager";
        public const string Specialist = "Specialist";

        public const string AnyReportRole = Admin + "," + Executive + "," + Llc + "," + Manager + "," + Specialist;

        public static readonly string[] All = { Admin, Executive, Llc, Manager, Specialist };

        // Roles whose access comes from their department (the access matrix
        // row for their home department, or their own access list).
        public static bool UsesDepartmentAccess(string role)
        {
            return role == Manager || role == Specialist;
        }

        public static bool IsValid(string role)
        {
            return All.Contains(role, StringComparer.OrdinalIgnoreCase);
        }

        public static string Normalize(string role)
        {
            return All.FirstOrDefault(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));
        }
    }

    public class AdminAccess
    {
        public string Username { get; set; }
        public string Role { get; set; }
        public string HomeDepartmentName { get; set; }

        // True when the access matrix gives this Manager's department "All"
        // (e.g. Human Resource Management).
        public bool AllDepartments { get; set; }

        // Department names as reporting sees them (Departments.DepartmentName).
        public HashSet<string> Departments { get; set; }

        public bool IsAdmin { get { return Role == AppRoles.Admin; } }

        public bool SeesAllDepartments
        {
            get { return Role == AppRoles.Admin || Role == AppRoles.Executive || (AppRoles.UsesDepartmentAccess(Role) && AllDepartments); }
        }

        public bool CanSeeDepartment(string departmentName)
        {
            if (SeesAllDepartments) return true;
            if (string.IsNullOrWhiteSpace(departmentName)) return false;
            return Departments.Contains(departmentName.Trim());
        }

        // Restricts a department list (e.g. a filter dropdown) to the ones
        // this user may see.
        public List<string> FilterDepartments(IEnumerable<string> departmentNames)
        {
            return departmentNames.Where(CanSeeDepartment).ToList();
        }
    }

    // One user as shown on Account/Users.
    public class AdminUserRow
    {
        public AdminUserRow()
        {
            ExtraDepartmentIds = new List<int>();
            ExtraDepartmentNames = new List<string>();
        }

        public string Username { get; set; }
        public string Role { get; set; }
        public int? HomeDepartmentId { get; set; }
        public string HomeDepartmentName { get; set; }
        public List<int> ExtraDepartmentIds { get; set; }
        public List<string> ExtraDepartmentNames { get; set; }

        // The employee this login belongs to, if linked.
        public int? EmployeeId { get; set; }
        public string EmployeeName { get; set; }

        // Managers only: true when this person has their own access list
        // instead of their department's default from the access matrix.
        public bool CustomAccess { get; set; }

        // With CustomAccess (or for LLC): sees every department.
        public bool SeesAllDepartments { get; set; }

        // Filled in by the controller: a plain-English "can see" summary.
        public string CanSee { get; set; }
    }

    // One person in the "pick an employee" lists.
    public class EmployeePickRow
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public int? DepartmentId { get; set; }
        public string DepartmentName { get; set; }
    }

    // Login names made from an employee's name: "Thabo Peter Mokoena" ->
    // "thabo.mokoena", then "thabo.mokoena2", "thabo.mokoena3" ... if taken.
    public static class UsernameBuilder
    {
        public static string FromName(string fullName, Func<string, bool> isTaken)
        {
            // Apostrophes and backticks are dropped ("A`eeda" -> "aeeda",
            // "O'Brien" -> "obrien"); other punctuation separates words.
            var cleaned = new string((fullName ?? "")
                .Normalize(System.Text.NormalizationForm.FormD)
                .Where(c => c != '\'' && c != '`' && c != '\u2019' && c != '\u00B4')
                .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                .Select(c => char.IsLetter(c) ? char.ToLowerInvariant(c) : c == '-' ? '-' : ' ')
                .ToArray());
            var parts = cleaned.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim('-'))
                .Where(p => p.Length > 0)
                .ToArray();

            string baseName = parts.Length == 0 ? "user"
                : parts.Length == 1 ? parts[0]
                : parts[0] + "." + parts[parts.Length - 1];

            string candidate = baseName;
            for (int n = 2; isTaken(candidate); n++)
                candidate = baseName + n;
            return candidate;
        }
    }

    // One department's row of the access matrix.
    public class DepartmentViewRow
    {
        public DepartmentViewRow()
        {
            VisibleDepartments = new List<string>();
            VisibleDepartmentIds = new List<int>();
            Managers = new List<AdminUserRow>();
            Others = new List<AdminUserRow>();
        }

        public int DepartmentId { get; set; }
        public string DepartmentName { get; set; }
        public bool HasRules { get; set; }
        public bool SeesAll { get; set; }
        public List<int> VisibleDepartmentIds { get; set; }
        public List<string> VisibleDepartments { get; set; }

        // Logins with role Manager whose department is this one.
        public List<AdminUserRow> Managers { get; set; }

        // Everyone else with a login whose department is this one
        // (Executive, Specialist, LLC, Admin) - shown on the matrix so it's
        // clear who already has access, but not managed from there.
        public List<AdminUserRow> Others { get; set; }
    }

    // Temporary passwords for resets: 10 characters from an alphabet with
    // no look-alikes (0/O, 1/l/I), always including a digit, generated with
    // a cryptographic random source.
    public static class PasswordGenerator
    {
        private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz";
        private const string Digits = "23456789";

        public static string Generate(int length = 10)
        {
            string all = Letters + Digits;
            var chars = new char[length];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
            {
                var buffer = new byte[4];
                Func<int, int> next = max =>
                {
                    rng.GetBytes(buffer);
                    return (int)(BitConverter.ToUInt32(buffer, 0) % (uint)max);
                };

                for (int i = 0; i < length; i++)
                    chars[i] = all[next(all.Length)];

                // Guarantee at least one digit, in a random position.
                chars[next(length)] = Digits[next(Digits.Length)];
            }
            return new string(chars);
        }
    }

    public static class AdminAccessService
    {
        private const string CachePrefix = "AdminAccess:";
        private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

        // Returns null when the username isn't in dbo.Admins. Cached for a
        // few minutes so every request doesn't hit the database; call
        // Invalidate after changing someone's role or departments.
        public static AdminAccess Get(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return null;

            string key = CachePrefix + username.ToLowerInvariant();
            var cached = HttpRuntime.Cache[key] as AdminAccess;
            if (cached != null) return cached;

            var access = new dal().GetAdminAccess(username);
            if (access != null)
            {
                HttpRuntime.Cache.Insert(key, access, null,
                    DateTime.UtcNow.Add(CacheFor), Cache.NoSlidingExpiration);
            }
            return access;
        }

        public static void Invalidate(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return;
            HttpRuntime.Cache.Remove(CachePrefix + username.ToLowerInvariant());
        }

        // Forget everyone's cached access, e.g. after the matrix changes,
        // so the new rules apply on their next page load.
        public static void InvalidateAll()
        {
            var keys = new List<string>();
            var e = HttpRuntime.Cache.GetEnumerator();
            while (e.MoveNext())
            {
                var key = e.Key as string;
                if (key != null && key.StartsWith(CachePrefix)) keys.Add(key);
            }
            foreach (var key in keys) HttpRuntime.Cache.Remove(key);
        }

        // Plain-English summary of what someone can see, for Account/Users.
        public static string Describe(AdminAccess access)
        {
            if (access == null || access.Role == null) return "Nothing (no valid role)";
            if (access.SeesAllDepartments) return "All departments";
            if (access.Departments.Count == 0) return "Nothing yet - set a department";
            return string.Join(", ", access.Departments.OrderBy(d => d));
        }

        // Access for whoever is making the current request. Never null: an
        // unknown or unreadable user gets a "sees nothing" access object, so
        // callers can't accidentally fall through to unscoped data.
        public static AdminAccess Current(HttpContextBase context)
        {
            AdminAccess access = null;
            if (context != null && context.User != null && context.User.Identity.IsAuthenticated)
            {
                try { access = Get(context.User.Identity.Name); }
                catch { access = null; }
            }

            return access ?? new AdminAccess
            {
                Username = context != null && context.User != null ? context.User.Identity.Name : null,
                Role = null,
                Departments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            };
        }
    }

    // [Authorize(Roles=...)] that shows an "Access denied" page to someone
    // who IS logged in but lacks the role, instead of MVC's default of
    // bouncing them back to the login page in a loop.
    public class RoleAuthorizeAttribute : AuthorizeAttribute
    {
        protected override void HandleUnauthorizedRequest(AuthorizationContext filterContext)
        {
            var user = filterContext.HttpContext.User;
            if (user != null && user.Identity.IsAuthenticated)
            {
                if (filterContext.HttpContext.Request.IsAjaxRequest())
                {
                    filterContext.HttpContext.Response.StatusCode = 403;
                    filterContext.Result = new JsonResult
                    {
                        Data = new { success = false, message = "You don't have access to this." },
                        JsonRequestBehavior = JsonRequestBehavior.AllowGet
                    };
                    return;
                }

                filterContext.HttpContext.Response.StatusCode = 403;
                filterContext.HttpContext.Response.TrySkipIisCustomErrors = true;
                filterContext.Result = new ViewResult { ViewName = "~/Views/Shared/AccessDenied.cshtml" };
                return;
            }

            base.HandleUnauthorizedRequest(filterContext);
        }
    }

    // Anti-forgery check for the sign-in form only. The token on a sign-in
    // form is usually issued while the visitor is still anonymous, but by
    // the time it's submitted they may already be signed in (second tab,
    // Back button, signing in as someone else). The standard
    // [ValidateAntiForgeryToken] then throws "token was meant for user ''"
    // and shows an error page. This accepts the token if it is valid for
    // either the anonymous visitor or the current user, so CSRF protection
    // stays in place but sign-in always works.
    public class ValidateLoginAntiForgeryTokenAttribute : FilterAttribute, IAuthorizationFilter
    {
        public void OnAuthorization(AuthorizationContext filterContext)
        {
            var http = filterContext.HttpContext;
            var original = http.User;
            try
            {
                http.User = new GenericPrincipal(new GenericIdentity(string.Empty), new string[0]);
                AntiForgery.Validate();
                return;
            }
            catch (HttpAntiForgeryException)
            {
                if (original == null || !original.Identity.IsAuthenticated) throw;
            }
            finally
            {
                http.User = original;
            }

            // Token was issued while signed in as the current user.
            AntiForgery.Validate();
        }
    }
}
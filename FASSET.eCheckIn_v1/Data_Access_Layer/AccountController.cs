using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Mvc;
using System.Web.Security;
using FASSET.eCheckIn_v1.Data_Access_Layer;
using FASSET.eCheckIn_v1.Services;

namespace FASSET.eCheckIn_v1.Controllers
{
    public class AccountController : Controller
    {
        private readonly dal _dal = new dal();

        // GET: Account/Login — the page ASP.NET redirects to when someone
        // hits a protected URL directly without being logged in.
        // reauth=1 always shows the form, even if someone is already signed
        // in - used by the Dashboard links on public screens (QR page,
        // Calendar) so a PC left signed in can't be used to open reports.
        public ActionResult Login(string returnUrl, bool? reauth, bool? timedOut)
        {
            if (timedOut == true)
                ViewBag.InfoMessage = "You were signed out after " + (int)FormsAuthentication.Timeout.TotalMinutes
                    + " minutes with no activity. Please sign in again.";

            // Already signed in with a valid role: go straight on instead of
            // showing the form again (unless reauth was asked for).
            if (reauth != true && timedOut != true && User != null && User.Identity.IsAuthenticated)
            {
                var current = AdminAccessService.Current(HttpContext);
                if (current.Role != null)
                    return Redirect(ResolveRedirect(returnUrl, current));
            }

            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        // POST: Account/Login — handles BOTH the full-page form submit and
        // the AJAX call from the Calendar page's login modal.
        [HttpPost]
        [ValidateLoginAntiForgeryToken]
        public ActionResult Login(string username, string password, string returnUrl)
        {
            bool valid = false;
            string message = "Invalid username or password.";
            AdminAccess access = null;

            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                message = "Username and password are required.";
            }
            else
            {
                var storedHash = _dal.GetAdminPasswordHash(username);
                if (storedHash != null && PasswordHasher.VerifyPassword(password, storedHash))
                {
                    AdminAccessService.Invalidate(username);
                    access = AdminAccessService.Get(username);
                    if (access == null || access.Role == null)
                    {
                        // Correct password but no valid role in dbo.Admins:
                        // don't log them in to an account that can't see anything.
                        message = "Your account has no access role yet. Please contact ICT.";
                    }
                    else
                    {
                        valid = true;
                        FormsAuthentication.SetAuthCookie(username, false);
                    }
                }
            }

            string redirectUrl = valid ? ResolveRedirect(returnUrl, access) : null;

            if (Request.IsAjaxRequest())
            {
                return Json(new { success = valid, message = valid ? null : message, redirectUrl = valid ? redirectUrl : null });
            }

            if (valid)
                return Redirect(redirectUrl);

            ViewBag.ErrorMessage = message;
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        // GET as well as POST: the top nav uses a plain link, the sidebar a form.
        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Post)]
        // timedOut=1 comes from the idle sign-out script (_IdleSignOut),
        // with returnUrl = the page they were on, so signing in again takes
        // them straight back there.
        public ActionResult Logout(bool? timedOut, string returnUrl)
        {
            if (User != null && User.Identity.IsAuthenticated)
                AdminAccessService.Invalidate(User.Identity.Name);
            FormsAuthentication.SignOut();
            if (Session != null) Session.Abandon();

            if (timedOut == true)
            {
                if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                    return RedirectToAction("Login", new { timedOut = true, returnUrl = returnUrl });
                return RedirectToAction("Login", new { timedOut = true });
            }
            // Back to the public QR code page (the site's home page).
            return RedirectToAction("Index", "QRCode");
        }

        // Called by the idle script while someone is active on a page
        // (mouse, keyboard) and by "Stay signed in": any signed-in request
        // renews the sign-in (sliding expiration), nothing else. Without
        // this, someone working on one page for longer than the timeout
        // would be signed out on the server and bounced to the login page
        // on their next click.
        [RoleAuthorize(Roles = AppRoles.AnyReportRole)]
        [OutputCache(NoStore = true, Duration = 0, Location = System.Web.UI.OutputCacheLocation.None)]
        public ActionResult KeepAlive()
        {
            return new HttpStatusCodeResult(204);
        }


        // GET: Account/CreateAdmin — Admin (ICT) only.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult CreateAdmin()
        {
            PopulateCreateAdminLists();
            return View();
        }

        // POST: Account/CreateAdmin - a login for an employee. Username
        // and password are optional: left blank, the username is made from
        // the employee's name and a password is generated and shown once.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult CreateAdmin(int? employeeId, string username, string password, string confirmPassword, string role, int? homeDepartmentId, int[] departmentIds)
        {
            PopulateCreateAdminLists();
            username = (username ?? "").Trim();
            string normalizedRole = AppRoles.Normalize(role);
            var departments = (departmentIds ?? new int[0]).Distinct().ToList();

            EmployeePickRow employee = null;
            if (employeeId.HasValue)
            {
                employee = _dal.GetEmployeesForPicker().FirstOrDefault(e => e.Id == employeeId.Value);
                if (employee == null)
                {
                    ViewBag.ErrorMessage = "That employee wasn't found (or isn't active).";
                    return View();
                }
                var existing = _dal.GetAdminUsers().FirstOrDefault(u => u.EmployeeId == employee.Id);
                if (existing != null)
                {
                    ViewBag.ErrorMessage = employee.Name + " already has a login: '" + existing.Username + "'. Edit that one instead.";
                    return View();
                }
                if (username.Length == 0)
                    username = UsernameBuilder.FromName(employee.Name, _dal.AdminUsernameExists);
                if (!homeDepartmentId.HasValue)
                    homeDepartmentId = employee.DepartmentId;
            }

            if (username.Length == 0)
            {
                ViewBag.ErrorMessage = "Pick an employee, or type a username.";
                return View();
            }

            bool generated = string.IsNullOrEmpty(password);
            if (!generated && password != confirmPassword)
            {
                ViewBag.ErrorMessage = "Passwords do not match.";
                return View();
            }
            if (!generated && password.Length < 8)
            {
                ViewBag.ErrorMessage = "Passwords must be at least 8 characters (or leave it blank to generate one).";
                return View();
            }

            string scopeError = ValidateScope(normalizedRole, homeDepartmentId, departments);
            if (scopeError != null)
            {
                ViewBag.ErrorMessage = scopeError;
                return View();
            }

            if (_dal.AdminUsernameExists(username))
            {
                ViewBag.ErrorMessage = "That username is already taken.";
                return View();
            }

            if (generated) password = PasswordGenerator.Generate();
            _dal.InsertAdmin(username, PasswordHasher.HashPassword(password), normalizedRole, homeDepartmentId,
                ScopedExtras(normalizedRole, departments), employee == null ? (int?)null : employee.Id);
            AdminAccessService.Invalidate(username);

            TempData["UsersMessage"] = "Login '" + username + "' created as " + normalizedRole
                + (employee != null ? " for " + employee.Name : "") + ".";
            if (generated)
            {
                TempData["ResetUser"] = username;
                TempData["ResetPassword"] = password;
            }
            return RedirectToAction("Logins");
        }

        // GET: Account/Users - the department access matrix: what a Manager
        // in each department can see. Editable here, stored in
        // dbo.DepartmentViewMatrix. Admin only.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Users(int? open)
        {
            ViewBag.OpenDepartment = open;
            var matrix = _dal.GetDepartmentViewMatrix();
            var people = _dal.GetAdminUsers().Where(u => u.HomeDepartmentId.HasValue && u.Role != null).ToList();
            foreach (var row in matrix)
            {
                row.Managers = people.Where(p => p.HomeDepartmentId == row.DepartmentId && p.Role == AppRoles.Manager).ToList();
                row.Others = people.Where(p => p.HomeDepartmentId == row.DepartmentId && p.Role != AppRoles.Manager)
                    .OrderBy(p => p.Role).ThenBy(p => p.EmployeeName ?? p.Username).ToList();
            }

            ViewBag.Matrix = matrix;
            ViewBag.DepartmentOptions = _dal.GetDepartmentIdNames();
            ViewBag.Employees = _dal.GetEmployeesForPicker();
            ViewBag.CurrentUser = User.Identity.Name;
            return View();
        }

        // POST: Account/AssignManager - make an employee a Manager of a
        // department. Creates their login if they don't have one yet (the
        // generated username and password are shown once); an existing
        // Manager or LLC login is moved to this department.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult AssignManager(int departmentId, int? employeeId)
        {
            var row = _dal.GetDepartmentViewMatrix().FirstOrDefault(r => r.DepartmentId == departmentId);
            if (row == null) return HttpNotFound();

            var employee = employeeId.HasValue ? _dal.GetEmployeesForPicker().FirstOrDefault(e => e.Id == employeeId.Value) : null;
            if (employee == null)
            {
                TempData["UsersError"] = "Pick an employee to add as a manager.";
                return RedirectToAction("Users", new { open = departmentId });
            }

            var existing = _dal.GetAdminUsers().FirstOrDefault(u => u.EmployeeId == employee.Id);
            if (existing != null)
            {
                if (existing.Role == AppRoles.Admin || existing.Role == AppRoles.Executive)
                {
                    TempData["UsersError"] = employee.Name + " is " + existing.Role + " and already sees every department, so there's no need to add them as a manager. "
                        + "To change that, use Edit login on the Logins page.";
                }
                else
                {
                    // Moved to this department: start on its default access.
                    _dal.UpdateAdminUser(existing.Username, AppRoles.Manager, departmentId, new List<int>(), employee.Id,
                        customAccess: false, seesAll: false);
                    AdminAccessService.Invalidate(existing.Username);
                    TempData["UsersMessage"] = employee.Name + " (" + existing.Username + ") is now a Manager of " + row.DepartmentName + ".";
                }
                return RedirectToAction("Users", new { open = departmentId });
            }

            string username = UsernameBuilder.FromName(employee.Name, _dal.AdminUsernameExists);
            string password = PasswordGenerator.Generate();
            _dal.InsertAdmin(username, PasswordHasher.HashPassword(password), AppRoles.Manager, departmentId, new List<int>(), employee.Id);
            AdminAccessService.Invalidate(username);

            TempData["UsersMessage"] = employee.Name + " is now a Manager of " + row.DepartmentName + ".";
            TempData["ResetUser"] = username;
            TempData["ResetPassword"] = password;
            return RedirectToAction("Users", new { open = departmentId });
        }

        // POST: Account/RemoveManager - takes away someone's Manager access
        // by deleting their login. Only Manager logins can be removed here.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RemoveManager(string username, int departmentId)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null || user.Role != AppRoles.Manager)
            {
                TempData["UsersError"] = "Only Manager logins can be removed here.";
            }
            else
            {
                _dal.DeleteAdminUser(user.Username);
                AdminAccessService.Invalidate(user.Username);
                TempData["UsersMessage"] = "Removed " + (user.EmployeeName ?? user.Username) + " as a manager (their login was deleted).";
            }
            return RedirectToAction("Users", new { open = departmentId });
        }

        // POST: Account/SaveAccess - one department's row of the matrix.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveAccess(int departmentId, bool? seesAll, int[] visibleDepartmentIds)
        {
            var row = _dal.GetDepartmentViewMatrix().FirstOrDefault(r => r.DepartmentId == departmentId);
            if (row == null) return HttpNotFound();

            _dal.SaveDepartmentAccess(departmentId, seesAll == true, visibleDepartmentIds);
            AdminAccessService.InvalidateAll();

            TempData["UsersMessage"] = "Saved the default access for " + row.DepartmentName + ".";
            return RedirectToAction("Users", new { open = departmentId });
        }

        // POST: Account/SaveManagerAccess - one Manager's own access, so two
        // managers in the same department can see different things.
        // useDefault=true puts them back on the department's default.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult SaveManagerAccess(string username, int departmentId, bool? useDefault, bool? seesAll, int[] departmentIds)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null || !AppRoles.UsesDepartmentAccess(user.Role))
            {
                TempData["UsersError"] = "Only Manager and Specialist logins have their own access here.";
                return RedirectToAction("Users", new { open = departmentId });
            }

            bool custom = useDefault != true;
            var ids = (departmentIds ?? new int[0]).Distinct().ToList();
            if (!_dal.SaveManagerAccess(user.Username, custom, seesAll == true, ids))
            {
                TempData["UsersError"] = "Per-person access needs the database update first: run SQL/005_manager_own_access.sql.";
                return RedirectToAction("Users", new { open = departmentId });
            }
            AdminAccessService.Invalidate(user.Username);

            string who = user.EmployeeName ?? user.Username;
            TempData["UsersMessage"] = custom
                ? "Saved " + who + "'s own access."
                : who + " now uses the department's default access.";
            return RedirectToAction("Users", new { open = departmentId });
        }

        // GET: Account/Logins - every login, what they can see, with edit,
        // password reset and delete. Admin only.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult Logins()
        {
            var users = _dal.GetAdminUsers();
            foreach (var u in users)
            {
                AdminAccess access = null;
                try { access = _dal.GetAdminAccess(u.Username); } catch { access = null; }
                u.CanSee = AdminAccessService.Describe(access);
            }

            ViewBag.Users = users;
            ViewBag.CurrentUser = User.Identity.Name;
            return View();
        }

        // GET: Account/EditUser?username=...
        [RoleAuthorize(Roles = AppRoles.Admin)]
        public ActionResult EditUser(string username)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null) return HttpNotFound();

            // A Manager who had extra departments on top of the department
            // default (older setup) is shown as "own access" with the same
            // departments ticked, so nothing they can see is lost on save.
            if (AppRoles.UsesDepartmentAccess(user.Role) && !user.CustomAccess && user.ExtraDepartmentIds.Count > 0)
            {
                var row = _dal.GetDepartmentViewMatrix().FirstOrDefault(r => r.DepartmentId == user.HomeDepartmentId);
                user.CustomAccess = true;
                if (row != null && row.SeesAll)
                {
                    user.SeesAllDepartments = true;
                }
                else
                {
                    var ids = new List<int>(user.ExtraDepartmentIds);
                    if (row != null && row.HasRules) ids.AddRange(row.VisibleDepartmentIds);
                    else if (user.HomeDepartmentId.HasValue) ids.Add(user.HomeDepartmentId.Value);
                    user.ExtraDepartmentIds = ids.Distinct().ToList();
                }
            }

            PopulateCreateAdminLists();
            ViewBag.Matrix = _dal.GetDepartmentViewMatrix();
            ViewBag.EditUser = user;
            ViewBag.CurrentUser = User.Identity.Name;
            return View();
        }

        // POST: Account/EditUser
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        // accessMode (Managers): "default" = the department's row of the
        // access matrix, "own" = only what is ticked here (or seesAll).
        public ActionResult EditUser(string username, string role, int? homeDepartmentId, int[] departmentIds, int? employeeId, string accessMode, bool? seesAll)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null) return HttpNotFound();

            string normalizedRole = AppRoles.Normalize(role);
            var departments = (departmentIds ?? new int[0]).Distinct().ToList();

            string error = ValidateScope(normalizedRole, homeDepartmentId, departments);
            if (error == null && user.Role == AppRoles.Admin && normalizedRole != AppRoles.Admin
                && _dal.CountAdminsWithRole(AppRoles.Admin) <= 1)
            {
                error = "This is the only Admin. Make someone else an Admin first.";
            }
            if (error == null && employeeId.HasValue)
            {
                var other = _dal.GetAdminUsers().FirstOrDefault(u => u.EmployeeId == employeeId.Value
                    && !string.Equals(u.Username, user.Username, StringComparison.OrdinalIgnoreCase));
                if (other != null) error = "That employee already has a login: '" + other.Username + "'.";
            }

            bool ownAccess = AppRoles.UsesDepartmentAccess(normalizedRole) && accessMode == "own";
            bool allDepartments = ownAccess && seesAll == true;

            if (error != null)
            {
                PopulateCreateAdminLists();
                ViewBag.Matrix = _dal.GetDepartmentViewMatrix();
                ViewBag.CurrentUser = User.Identity.Name;
                user.Role = normalizedRole ?? user.Role;
                user.HomeDepartmentId = homeDepartmentId;
                user.ExtraDepartmentIds = departments;
                user.EmployeeId = employeeId;
                user.CustomAccess = ownAccess;
                user.SeesAllDepartments = allDepartments;
                ViewBag.EditUser = user;
                ViewBag.ErrorMessage = error;
                return View();
            }

            // Managers on the department default keep no ticked departments;
            // with their own access, the ticked ones are their whole list.
            List<int> extras;
            if (normalizedRole == AppRoles.Llc) extras = departments;
            else if (ownAccess && !allDepartments) extras = departments;
            else extras = new List<int>();

            _dal.UpdateAdminUser(user.Username, normalizedRole, homeDepartmentId, extras, employeeId,
                customAccess: ownAccess, seesAll: allDepartments);
            AdminAccessService.Invalidate(user.Username);

            TempData["UsersMessage"] = "Saved changes to '" + user.Username + "'.";
            return RedirectToAction("Logins");
        }

        // POST: Account/ResetPassword - sets a new random password and shows
        // it ONCE on the Users page. Passwords are stored as one-way hashes,
        // so nobody (Admin included) can ever view an existing password.
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        // from = "edit" or "users" sends them back to the page they came from.
        public ActionResult ResetPassword(string username, string from, int? departmentId)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null) return HttpNotFound();

            string newPassword = PasswordGenerator.Generate();
            _dal.SetAdminPassword(user.Username, PasswordHasher.HashPassword(newPassword));

            TempData["ResetUser"] = user.Username;
            TempData["ResetPassword"] = newPassword;
            TempData["UsersMessage"] = "New password set for '" + user.Username + "'.";
            return BackTo(from, user.Username, departmentId);
        }

        // POST: Account/DeleteUser
        [RoleAuthorize(Roles = AppRoles.Admin)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult DeleteUser(string username, string from, int? departmentId)
        {
            var user = _dal.GetAdminUser(username);
            if (user == null) return HttpNotFound();

            if (string.Equals(user.Username, User.Identity.Name, StringComparison.OrdinalIgnoreCase))
            {
                TempData["UsersError"] = "You can't delete your own login.";
            }
            else if (user.Role == AppRoles.Admin && _dal.CountAdminsWithRole(AppRoles.Admin) <= 1)
            {
                TempData["UsersError"] = "This is the only Admin and can't be deleted.";
            }
            else
            {
                _dal.DeleteAdminUser(user.Username);
                AdminAccessService.Invalidate(user.Username);
                TempData["UsersMessage"] = "Deleted '" + user.Username + "'.";
                if (from == "edit") from = null; // the edit page no longer exists
            }
            return BackTo(from, user.Username, departmentId);
        }

        private ActionResult BackTo(string from, string username, int? departmentId)
        {
            if (from == "edit") return RedirectToAction("EditUser", new { username = username });
            if (from == "users") return RedirectToAction("Users", new { open = departmentId });
            return RedirectToAction("Logins");
        }

        // GET: Account/ChangePassword - any signed-in user changes their own
        // password (e.g. after an Admin reset).
        [RoleAuthorize(Roles = AppRoles.AnyReportRole)]
        public ActionResult ChangePassword()
        {
            return View();
        }

        [RoleAuthorize(Roles = AppRoles.AnyReportRole)]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult ChangePassword(string currentPassword, string newPassword, string confirmPassword)
        {
            string username = User.Identity.Name;
            var storedHash = _dal.GetAdminPasswordHash(username);

            if (storedHash == null || string.IsNullOrEmpty(currentPassword) || !PasswordHasher.VerifyPassword(currentPassword, storedHash))
                ViewBag.ErrorMessage = "Your current password is not correct.";
            else if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
                ViewBag.ErrorMessage = "The new password must be at least 8 characters.";
            else if (newPassword != confirmPassword)
                ViewBag.ErrorMessage = "The new passwords do not match.";
            else if (newPassword == currentPassword)
                ViewBag.ErrorMessage = "Choose a password different from your current one.";

            if (ViewBag.ErrorMessage != null) return View();

            _dal.SetAdminPassword(username, PasswordHasher.HashPassword(newPassword));
            ViewBag.SuccessMessage = "Your password has been changed.";
            return View();
        }

        // Role rules shared by create and edit.
        private static string ValidateScope(string role, int? homeDepartmentId, List<int> departments)
        {
            if (role == null) return "Choose a role.";
            if (AppRoles.UsesDepartmentAccess(role) && !homeDepartmentId.HasValue)
                return role + "s need a department - it decides what they see (access matrix).";
            if (role == AppRoles.Llc && departments.Count == 0)
                return "LLC members need at least one department ticked.";
            return null;
        }

        // Admin and Executive see everything, so ticked departments aren't stored for them.
        private static List<int> ScopedExtras(string role, List<int> departments)
        {
            return AppRoles.UsesDepartmentAccess(role) || role == AppRoles.Llc ? departments : new List<int>();
        }

        // Where to send someone after signing in. Everyone goes to the
        // dashboard (Reports), where their role's department limits apply,
        // unless they were on their way to a specific page their role can
        // open - e.g. an Admin pressing Edit on the calendar goes to
        // Schedule/Edit. Public pages (the QR page, Calendar, Check In) and
        // anything outside this site are never used as the destination.
        private string ResolveRedirect(string returnUrl, AdminAccess access)
        {
            string dashboard = Url.Action("Index", "Reports");
            if (access == null || access.Role == null) return dashboard;
            if (string.IsNullOrWhiteSpace(returnUrl) || !Url.IsLocalUrl(returnUrl)) return dashboard;

            string path = returnUrl.Split('?', '#')[0].TrimEnd('/').ToLowerInvariant();
            string root = (Request.ApplicationPath ?? "/").TrimEnd('/').ToLowerInvariant();
            if (root.Length > 0 && path.StartsWith(root)) path = path.Substring(root.Length);

            string[] reportPages = { "/reports", "/employees/directory", "/employees/history", "/account/changepassword" };
            string[] adminPages = { "/schedule/edit", "/schedule/import", "/settings", "/employees", "/account/createadmin", "/account/users", "/account/logins", "/account/edituser" };

            if (reportPages.Any(p => path == p || path.StartsWith(p + "/")))
                return returnUrl;
            if (adminPages.Any(p => path == p || path.StartsWith(p + "/")))
                return access.IsAdmin ? returnUrl : dashboard;

            return dashboard;
        }

        private void PopulateCreateAdminLists()
        {
            ViewBag.Roles = AppRoles.All;
            ViewBag.DepartmentOptions = _dal.GetDepartmentIdNames();
            ViewBag.Employees = _dal.GetEmployeesForPicker();
        }
    }
}
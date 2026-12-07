using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Web.Mvc;
using FASSET.eCheckIn_v1.Services;

namespace FASSET.eCheckIn_v1.Controllers
{
    // Self-contained monitoring page. It intentionally does NOT use
    // [RoleAuthorize] (that resolves the role from the DB - unavailable when
    // the DB is the thing that's broken). It only requires a valid sign-in
    // (Forms cookie, no DB hit), and every query uses a short timeout and is
    // wrapped, so the page always renders and reports "unreachable" instead
    // of hanging the way a normal page would.

    [RoleAuthorize(Roles = AppRoles.Admin)]
    public class HealthController : Controller
    {
        private const int DbTimeoutSeconds = 5;

        protected override void OnActionExecuting(ActionExecutingContext ctx)
        {
            if (User == null || !User.Identity.IsAuthenticated)
                ctx.Result = new RedirectResult("~/Account/Login?returnUrl=/Health");
            base.OnActionExecuting(ctx);
        }

        // GET: /Health
        public ActionResult Index() { return View(); }

        // GET: /Health/Ping - live status, polled by the page.
        [HttpGet]
        public ActionResult Ping()
        {
            bool sqlOk = false; long sqlMs = -1;
            int errorsLastHour = 0, errorsToday = 0; string detail = null;

            var sw = Stopwatch.StartNew();
            try
            {
                using (var cn = new SqlConnection(ShortConn()))
                using (var cmd = new SqlCommand("SELECT 1", cn))
                {
                    cmd.CommandTimeout = DbTimeoutSeconds;
                    cn.Open(); cmd.ExecuteScalar(); sqlOk = true;
                }
                sqlMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex) { sqlOk = false; sqlMs = sw.ElapsedMilliseconds; detail = ex.Message; }

            if (sqlOk)
            {
                try
                {
                    using (var cn = new SqlConnection(ShortConn()))
                    using (var cmd = new SqlCommand(
                        @"SELECT
                            SUM(CASE WHEN date_created >= DATEADD(HOUR,-1,GETDATE()) THEN 1 ELSE 0 END),
                            SUM(CASE WHEN date_created >= CAST(GETDATE() AS DATE)      THEN 1 ELSE 0 END)
                          FROM dbo.ErrorLog", cn))
                    {
                        cmd.CommandTimeout = DbTimeoutSeconds; cn.Open();
                        using (var r = cmd.ExecuteReader())
                            if (r.Read())
                            {
                                errorsLastHour = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                                errorsToday = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                            }
                    }
                }
                catch { /* counts are best-effort */ }
            }

            return Json(new
            {
                sqlOk,
                sqlMs,
                errorsLastHour,
                errorsToday,
                detail,
                serverTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            },
                JsonRequestBehavior.AllowGet);
        }

        // GET: /Health/Errors?hours=2160&take=500
        [HttpGet]
        public ActionResult Errors(int hours = 2160, int take = 500)
        {
            var list = new List<object>(); string error = null;
            if (take < 1) take = 1; if (take > 1000) take = 1000;
            try
            {
                string where = hours > 0 ? "WHERE el.date_created >= DATEADD(HOUR, -@hours, GETDATE())" : "";
                using (var cn = new SqlConnection(ShortConn()))
                using (var cmd = new SqlCommand(
                    "SELECT TOP (@take) el.err_id, el.sys_err_desc, el.app_err_desc, el.sys_err_severity, el.sys_err_state, " +
                    "el.date_created, el.is_valid, e.Name AS EmployeeName, " +
                    "COALESCE(d.DepartmentName, e.DepartmentName) AS DepartmentName " +
                    "FROM dbo.ErrorLog el " +
                    "LEFT JOIN dbo.Employees e ON e.Id = el.actioned_user " +
                    "LEFT JOIN dbo.Departments d ON TRY_CAST(e.DepartmentName AS INT) = d.Id " +
                    where + " ORDER BY el.date_created DESC", cn))
                {
                    cmd.CommandTimeout = DbTimeoutSeconds;
                    cmd.Parameters.AddWithValue("@take", take);
                    if (hours > 0) cmd.Parameters.AddWithValue("@hours", hours);
                    cn.Open();
                    using (var r = cmd.ExecuteReader())
                        while (r.Read())
                            list.Add(new
                            {
                                errId = r["err_id"] is DBNull ? (int?)null : Convert.ToInt32(r["err_id"]),
                                sysErr = r["sys_err_desc"] as string,
                                appErr = r["app_err_desc"] as string,
                                severity = r["sys_err_severity"] is DBNull ? (int?)null : Convert.ToInt32(r["sys_err_severity"]),
                                state = r["sys_err_state"] is DBNull ? (int?)null : Convert.ToInt32(r["sys_err_state"]),
                                date = r["date_created"] is DBNull ? null : Convert.ToDateTime(r["date_created"]).ToString("yyyy-MM-dd HH:mm:ss"),
                                isValid = r["is_valid"] is DBNull ? (int?)null : Convert.ToInt32(r["is_valid"]),
                                name = r["EmployeeName"] as string,
                                dept = r["DepartmentName"] as string
                            });
                }
            }
            catch (Exception ex) { error = ex.Message; }
            return Json(new { rows = list, error }, JsonRequestBehavior.AllowGet);
        }

        private static string ShortConn()
        {
            var cs = ConfigurationManager.ConnectionStrings["DefaultConnection"].ConnectionString;
            return new SqlConnectionStringBuilder(cs) { ConnectTimeout = DbTimeoutSeconds }.ConnectionString;
        }
    }
}
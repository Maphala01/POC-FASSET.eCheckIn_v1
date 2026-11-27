using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using FASSET.eCheckIn_v1.Models;

namespace FASSET.eCheckIn_v1.Services
{
    // Checks one submitted event form against its fields: Required, the
    // built-in checks (email, SA phone, SA ID number, number, date, max
    // length) and that choices are among the field's options. Runs on the
    // server for every submission; the same rules run in the browser only
    // to give quicker feedback.
    public static class EventFormValidator
    {
        public const int DefaultTextMax = 500;
        public const int DefaultTextAreaMax = 4000;
        public const string MultiSeparator = "; ";

        private static readonly Regex EmailPattern = new Regex(
            @"^[^\s@<>()\[\]\\,;:""]+@[^\s@<>()\[\]\\,;:""]+\.[A-Za-z]{2,}$",
            RegexOptions.Compiled);

        // rawValues: field id -> submitted value(s). Checkbox lists send
        // several values; everything else sends one (or none).
        // Returns errors by field id; cleaned holds the values to store.
        public static Dictionary<int, string> Validate(
            IEnumerable<EventFieldModel> fields,
            IDictionary<int, string[]> rawValues,
            out Dictionary<int, string> cleaned)
        {
            var errors = new Dictionary<int, string>();
            cleaned = new Dictionary<int, string>();

            foreach (var field in fields)
            {
                string[] raw;
                rawValues.TryGetValue(field.Id, out raw);
                var values = (raw ?? new string[0])
                    .Select(v => (v ?? "").Trim())
                    .Where(v => v.Length > 0)
                    .ToList();

                string error;
                string value = Check(field, values, out error);
                if (error != null) errors[field.Id] = error;
                else if (value != null) cleaned[field.Id] = value;
            }
            return errors;
        }

        private static string Check(EventFieldModel field, List<string> values, out string error)
        {
            error = null;
            string type = field.FieldType;

            if (type == EventFieldTypes.Toggle)
            {
                bool on = values.Any(v => v == "Yes" || v == "true" || v == "on");
                if (field.IsRequired && !on)
                {
                    error = "Switch this on to continue.";
                    return null;
                }
                return on ? "Yes" : "No";
            }

            if (type == EventFieldTypes.Checkboxes)
            {
                var options = field.OptionList;
                var picked = values
                    .Select(v => options.FirstOrDefault(o => string.Equals(o, v, StringComparison.OrdinalIgnoreCase)))
                    .Where(v => v != null)
                    .Distinct()
                    .ToList();
                if (picked.Count != values.Distinct(StringComparer.OrdinalIgnoreCase).Count())
                {
                    error = "Choose from the options shown.";
                    return null;
                }
                if (field.IsRequired && picked.Count == 0)
                {
                    error = "Tick at least one.";
                    return null;
                }
                // Keep the order the options are listed in.
                return picked.Count == 0 ? null
                    : string.Join(MultiSeparator, options.Where(o => picked.Contains(o)));
            }

            string value = values.FirstOrDefault();
            if (value == null)
            {
                if (field.IsRequired) error = "This is required.";
                return null;
            }

            switch (type)
            {
                case EventFieldTypes.Radio:
                case EventFieldTypes.Dropdown:
                case EventFieldTypes.Employee:
                case EventFieldTypes.Department:
                    {
                        // employee / department: OptionList is filled from the
                        // database when the form is loaded, so the same
                        // "must be one of the options" check applies.
                        var match = field.OptionList.FirstOrDefault(o => string.Equals(o, value, StringComparison.OrdinalIgnoreCase));
                        if (match == null) error = "Choose one of the options shown.";
                        return match;
                    }

                case EventFieldTypes.Email:
                    if (value.Length > 254 || !EmailPattern.IsMatch(value))
                    {
                        error = "Enter a valid email address, like name@company.co.za.";
                        return null;
                    }
                    return value;

                case EventFieldTypes.Phone:
                    {
                        string normalised = NormalisePhone(value);
                        if (normalised == null) error = "Enter a South African number, like 082 123 4567 or +27 82 123 4567.";
                        return normalised;
                    }

                case EventFieldTypes.IdNumber:
                    {
                        string digits = Regex.Replace(value, @"\s", "");
                        if (!IsValidSaId(digits))
                        {
                            error = "Enter a valid 13-digit South African ID number.";
                            return null;
                        }
                        return digits;
                    }

                case EventFieldTypes.Number:
                    {
                        decimal number;
                        if (!decimal.TryParse(value.Replace(" ", "").Replace(",", "."), NumberStyles.Number, CultureInfo.InvariantCulture, out number))
                        {
                            error = "Enter a number.";
                            return null;
                        }
                        return number.ToString(CultureInfo.InvariantCulture);
                    }

                case EventFieldTypes.Date:
                    {
                        DateTime date;
                        if (!DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                        {
                            error = "Enter a date.";
                            return null;
                        }
                        return date.ToString("yyyy-MM-dd");
                    }

                default: // text, textarea
                    {
                        int max = field.MaxLength ?? (type == EventFieldTypes.TextArea ? DefaultTextAreaMax : DefaultTextMax);
                        if (value.Length > max)
                        {
                            error = "Keep this to " + max + " characters or fewer (now " + value.Length + ").";
                            return null;
                        }
                        return value;
                    }
            }
        }

        // 082 123 4567, 0821234567, +27 82 123 4567, 27821234567 -> 0821234567.
        // Returns null if it isn't a 10-digit SA number.
        public static string NormalisePhone(string value)
        {
            string digits = Regex.Replace(value ?? "", @"[\s\-\(\)\.]", "");
            if (digits.StartsWith("+27")) digits = "0" + digits.Substring(3);
            else if (digits.StartsWith("0027")) digits = "0" + digits.Substring(4);
            else if (digits.StartsWith("27") && digits.Length == 11) digits = "0" + digits.Substring(2);

            if (!Regex.IsMatch(digits, @"^0[1-9]\d{8}$")) return null;
            return digits;
        }

        // 13 digits, a real date of birth (YYMMDD) and a correct Luhn check digit.
        public static bool IsValidSaId(string id)
        {
            if (id == null || !Regex.IsMatch(id, @"^\d{13}$")) return false;

            int month = int.Parse(id.Substring(2, 2));
            int day = int.Parse(id.Substring(4, 2));
            if (month < 1 || month > 12 || day < 1 || day > 31) return false;
            // 29 Feb is fine for both centuries' leap years; just check the day fits the month.
            if (day > DateTime.DaysInMonth(2000, month)) return false;

            int sum = 0;
            for (int i = 0; i < 13; i++)
            {
                int d = id[12 - i] - '0';
                if (i % 2 == 1)
                {
                    d *= 2;
                    if (d > 9) d -= 9;
                }
                sum += d;
            }
            return sum % 10 == 0;
        }

        // Checks a field list built in the form builder before it's saved.
        public static string CheckFieldDefinitions(IList<EventFieldInput> fields)
        {
            if (fields == null || fields.Count == 0) return "Add at least one field to the form.";
            if (fields.Count > 60) return "A form can have at most 60 fields.";

            for (int i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                string where = "Field " + (i + 1);
                if (string.IsNullOrWhiteSpace(f.Label)) return where + " needs a label.";
                if (f.Label.Trim().Length > 200) return where + ": keep the label to 200 characters.";
                if (!EventFieldTypes.IsValid(f.FieldType)) return where + " (" + f.Label + ") has an unknown type.";
                if (EventFieldTypes.HasOptions(f.FieldType))
                {
                    var options = new EventFieldModel { Options = f.Options }.OptionList;
                    if (options.Count < 2) return "'" + f.Label.Trim() + "' needs at least two options (one per line).";
                    if (options.Count > 100) return "'" + f.Label.Trim() + "' can have at most 100 options.";
                    if (options.Any(o => o.Length > 200)) return "'" + f.Label.Trim() + "': keep each option to 200 characters.";
                }
                if (f.MaxLength.HasValue && (f.MaxLength < 1 || f.MaxLength > 4000))
                    return "'" + f.Label.Trim() + "': max length must be between 1 and 4000.";
            }
            return null;
        }
    }
}

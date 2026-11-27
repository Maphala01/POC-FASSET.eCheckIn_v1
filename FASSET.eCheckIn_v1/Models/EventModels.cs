using System;
using System.Collections.Generic;
using System.Linq;

namespace FASSET.eCheckIn_v1.Models
{
    // Field types an event form can use. The value is what's stored in
    // dbo.EventFields.FieldType; the label is what the form builder shows.
    public static class EventFieldTypes
    {
        public const string Text = "text";
        public const string TextArea = "textarea";
        public const string Number = "number";
        public const string Email = "email";
        public const string Phone = "phone";
        public const string IdNumber = "idnumber";
        public const string Date = "date";
        public const string Radio = "radio";
        public const string Checkboxes = "checkboxes";
        public const string Toggle = "toggle";
        public const string Dropdown = "dropdown";
        // Internal events: a searchable dropdown filled from the database.
        public const string Employee = "employee";     // dbo.Employees
        public const string Department = "department";  // dbo.Departments

        public static readonly KeyValuePair<string, string>[] All =
        {
            new KeyValuePair<string, string>(Text, "Text"),
            new KeyValuePair<string, string>(TextArea, "Long text"),
            new KeyValuePair<string, string>(Email, "Email"),
            new KeyValuePair<string, string>(Phone, "Phone (SA)"),
            new KeyValuePair<string, string>(IdNumber, "SA ID number"),
            new KeyValuePair<string, string>(Number, "Number"),
            new KeyValuePair<string, string>(Date, "Date"),
            new KeyValuePair<string, string>(Radio, "Radio buttons"),
            new KeyValuePair<string, string>(Checkboxes, "Checkboxes"),
            new KeyValuePair<string, string>(Dropdown, "Dropdown"),
            new KeyValuePair<string, string>(Toggle, "Toggle (yes / no)"),
            new KeyValuePair<string, string>(Employee, "Employee (search)"),
            new KeyValuePair<string, string>(Department, "Department (search)")
        };

        public static bool IsValid(string type)
        {
            return All.Any(t => t.Key == type);
        }

        // Types where the Admin types the options in the builder.
        public static bool HasOptions(string type)
        {
            return type == Radio || type == Checkboxes || type == Dropdown;
        }

        // Types whose options come from the database (staff / departments),
        // not from the builder. They render as a searchable dropdown.
        public static bool IsDbOptions(string type)
        {
            return type == Employee || type == Department;
        }

        // Render as a searchable dropdown: the ones with a long option list.
        public static bool IsSearchable(string type)
        {
            return type == Dropdown || type == Employee || type == Department;
        }

        // Types where a maximum length makes sense.
        public static bool HasMaxLength(string type)
        {
            return type == Text || type == TextArea;
        }

        public static string LabelFor(string type)
        {
            var match = All.FirstOrDefault(t => t.Key == type);
            return match.Value ?? type;
        }
    }

    public class EventModel
    {
        public EventModel()
        {
            Fields = new List<EventFieldModel>();
        }

        public int Id { get; set; }
        public string Title { get; set; }
        public string Venue { get; set; }
        public string Description { get; set; }
        public DateTime StartsAt { get; set; }
        public DateTime EndsAt { get; set; }
        public bool IsActive { get; set; }
        public bool RequireLocation { get; set; }
        public string ConsentText { get; set; }
        public string CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }

        // Filled in by the list query.
        public int RegistrationCount { get; set; }

        // Live (not deleted) fields, in order.
        public List<EventFieldModel> Fields { get; set; }

        public const string DefaultConsentText =
            "I agree that FASSET may use these details to record my attendance at this event and to contact me about it, "
            + "in line with the Protection of Personal Information Act (POPIA).";

        public string EffectiveConsentText
        {
            get { return string.IsNullOrWhiteSpace(ConsentText) ? DefaultConsentText : ConsentText; }
        }

        public bool IsOpenAt(DateTime sastNow)
        {
            return IsActive && sastNow >= StartsAt && sastNow <= EndsAt;
        }

        // "Open", "Opens later", "Closed", "Off" - for the admin list.
        public string StatusAt(DateTime sastNow)
        {
            if (!IsActive) return "Off";
            if (sastNow < StartsAt) return "Opens later";
            if (sastNow > EndsAt) return "Closed";
            return "Open";
        }
    }

    public class EventFieldModel
    {
        public int Id { get; set; }
        public int EventId { get; set; }
        public int SortOrder { get; set; }
        public string Label { get; set; }
        public string FieldType { get; set; }
        public bool IsRequired { get; set; }
        public string Placeholder { get; set; }
        public string HelpText { get; set; }
        public string Options { get; set; }
        public int? MaxLength { get; set; }
        public bool IsDeleted { get; set; }

        public List<string> OptionList
        {
            get
            {
                return (Options ?? "")
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(o => o.Trim())
                    .Where(o => o.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    // What the form builder posts back (as JSON) for one field.
    public class EventFieldInput
    {
        public int Id { get; set; }          // 0 = new field
        public string Label { get; set; }
        public string FieldType { get; set; }
        public bool IsRequired { get; set; }
        public string Placeholder { get; set; }
        public string HelpText { get; set; }
        public string Options { get; set; }
        public int? MaxLength { get; set; }
    }

    // One submitted form, with answers keyed by field id.
    public class EventRegistrationRow
    {
        public EventRegistrationRow()
        {
            Values = new Dictionary<int, string>();
        }

        public int Id { get; set; }
        public DateTime SubmittedAt { get; set; }
        public bool ConsentGiven { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public Dictionary<int, string> Values { get; set; }
    }

    // Result of trying to save a registration.
    public enum EventSubmitResult
    {
        Saved,
        Duplicate
    }
}

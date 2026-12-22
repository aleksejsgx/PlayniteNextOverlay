using System;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Playnite.SDK;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Safe wrapper around Playnite's ResourceProvider localization lookup.
    /// Always falls back to the supplied English text when Playnite resources
    /// are unavailable (for example inside standalone test harnesses).
    /// </summary>
    public static class Loc
    {
        public static string Get(string key, string fallback)
        {
            if (string.IsNullOrEmpty(key))
                return fallback;

            try
            {
                string value = ResourceProvider.GetString(key);
                if (!string.IsNullOrEmpty(value) && !value.StartsWith("<!", StringComparison.Ordinal))
                    return value;
            }
            catch
            {
            }

            return fallback;
        }

        public static string Format(string key, string fallback, params object[] args)
        {
            string template = Get(key, fallback);
            if (template == null)
                return string.Empty;

            try
            {
                return string.Format(CultureInfo.CurrentCulture, template, args);
            }
            catch
            {
                try
                {
                    return string.Format(CultureInfo.CurrentCulture, fallback ?? string.Empty, args);
                }
                catch
                {
                    return fallback ?? template;
                }
            }
        }

        public static string GetEnum(Enum value)
        {
            if (value == null)
                return string.Empty;

            string key = $"LOCPNO_Enum_{value.GetType().Name}_{value}";
            string localized = Get(key, null);
            if (!string.IsNullOrEmpty(localized))
                return localized;

            try
            {
                FieldInfo field = value.GetType().GetField(value.ToString());
                DescriptionAttribute attribute = field?.GetCustomAttribute<DescriptionAttribute>();
                if (attribute != null && !string.IsNullOrEmpty(attribute.Description))
                    return attribute.Description;
            }
            catch
            {
            }

            return value.ToString();
        }
    }
}

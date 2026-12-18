using System;
using System.Collections.Generic;
using System.Globalization;

namespace App_API.Utilities
{
    /// <summary>
    /// Represents a person's nickname position.
    /// </summary>
    public enum NicknamePosition
    {
        Start = 0,
        Middle = 1,
        End = 2
    }

    /// <summary>
    /// Centralised person name formatting. All API endpoints must use this
    /// so display output is consistent across the platform.
    /// </summary>
    public static class NameFormatter
    {
        /// <summary>
        /// Computes the display name from a person's name parts.
        /// A person without a nickname keeps their existing displayed name.
        /// </summary>
        public static string FormatDisplayName(
            string? firstName,
            string? surname,
            string? nickname,
            NicknamePosition? nicknamePosition)
        {
            var first = Normalize(firstName);
            var last = Normalize(surname);
            var nick = Normalize(nickname);

            if (string.IsNullOrEmpty(nick))
                return JoinParts(first, last);

            switch (nicknamePosition)
            {
                case NicknamePosition.Start:
                    // 'Mad' Mick Jones
                    return JoinParts($"'{nick}'", JoinParts(first, last));
                case NicknamePosition.Middle:
                    // Chris (Curly) Haigh
                    return JoinParts(first, $"({nick})", last);
                case NicknamePosition.End:
                    // Mick Jones (Mad)
                    return JoinParts(first, last, $"({nick})");
                default:
                    return JoinParts(first, last);
            }
        }

        private static string JoinParts(params string[] parts)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in parts)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(p);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Normalises a name part: trims and collapses internal whitespace.
        /// Punctuation is NOT stripped here; callers decide.
        /// </summary>
        public static string Normalize(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var collapsed = System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ").Trim();
            return collapsed;
        }

        /// <summary>
        /// Normalises a nickname for matching purposes: trim, collapse whitespace,
        /// remove surrounding punctuation (brackets, quotes) but keep the core text.
        /// </summary>
        public static string NormalizeNickname(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var trimmed = value.Trim();
            // Strip surrounding punctuation: " ' " ( " ' etc.
            while (trimmed.Length > 0)
            {
                var c = trimmed[0];
                if (char.IsWhiteSpace(c) || c == '\'' || c == '"' || c == '(' || c == ')')
                    trimmed = trimmed.Substring(1);
                else break;
            }
            while (trimmed.Length > 0)
            {
                var c = trimmed[trimmed.Length - 1];
                if (char.IsWhiteSpace(c) || c == '\'' || c == '"' || c == '(' || c == ')')
                    trimmed = trimmed.Substring(0, trimmed.Length - 1);
                else break;
            }
            return NormalizeNicknameCore(trimmed);
        }

        private static string NormalizeNicknameCore(string value)
        {
            return System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ").Trim();
        }
    }
}

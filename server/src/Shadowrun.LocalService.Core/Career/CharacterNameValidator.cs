using System.Text;

namespace Shadowrun.LocalService.Core.Career
{
    public static class CharacterNameValidator
    {
        public const int MaxCharacterNameLength = 18;

        public static string SanitizeForMutation(string rawName)
        {
            if (string.IsNullOrEmpty(rawName))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(rawName.Length);
            for (var i = 0; i < rawName.Length; i++)
            {
                var ch = rawName[i];
                if (char.IsControl(ch)
                    || ch == '"'
                    || ch == '['
                    || ch == ']'
                    || ch == '{'
                    || ch == '}'
                    || ch == ';')
                {
                    continue;
                }

                sb.Append(ch);
            }

            var sanitized = sb.ToString().Trim();
            if (sanitized.Length > MaxCharacterNameLength)
            {
                sanitized = sanitized.Substring(0, MaxCharacterNameLength).TrimEnd();
            }

            return sanitized;
        }
    }
}

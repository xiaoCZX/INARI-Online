using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace InariOnline.Core.Localization
{
    public static class PlaceholderFormatter
    {
        public static IReadOnlyCollection<string> GetTokens(string text)
        {
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return tokens;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '{') continue;
                int end = text.IndexOf('}', i + 1);
                if (end < 0) continue;
                string token = text.Substring(i + 1, end - i - 1);
                if (IsToken(token)) tokens.Add(token);
                i = end;
            }
            return tokens;
        }

        public static bool HasMatchingTokens(string reference, string candidate)
        {
            var a = GetTokens(reference);
            var b = GetTokens(candidate);
            if (a.Count != b.Count) return false;
            foreach (string token in a)
            {
                bool found = false;
                foreach (string candidateToken in b)
                    if (string.Equals(token, candidateToken, StringComparison.Ordinal)) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        public static string Format(string template, object[] indexedArgs, IReadOnlyDictionary<string, object> namedArgs)
        {
            if (string.IsNullOrEmpty(template)) return template ?? string.Empty;
            try
            {
                var output = new StringBuilder(template.Length);
                for (int i = 0; i < template.Length; i++)
                {
                    char current = template[i];
                    if (current == '{' && i + 1 < template.Length && template[i + 1] == '{')
                    {
                        output.Append('{');
                        i++;
                        continue;
                    }
                    if (current == '}' && i + 1 < template.Length && template[i + 1] == '}')
                    {
                        output.Append('}');
                        i++;
                        continue;
                    }
                    if (current != '{')
                    {
                        output.Append(current);
                        continue;
                    }

                    int end = template.IndexOf('}', i + 1);
                    if (end < 0) return template;
                    string token = template.Substring(i + 1, end - i - 1);
                    if (!IsToken(token)) return template;
                    object value = null;
                    bool found = false;
                    if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    {
                        if (indexedArgs != null && index >= 0 && index < indexedArgs.Length)
                        {
                            value = indexedArgs[index];
                            found = true;
                        }
                    }
                    else if (namedArgs != null && namedArgs.TryGetValue(token, out value)) found = true;
                    if (!found || value == null) return template;
                    output.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    i = end;
                }
                return output.ToString();
            }
            catch
            {
                return template;
            }
        }

        private static bool IsToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 64) return false;
            if (char.IsDigit(token[0]))
            {
                if (token.Length > 1 && token[0] == '0') return false;
                for (int i = 1; i < token.Length; i++) if (!char.IsDigit(token[i])) return false;
                return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out _);
            }
            if (!char.IsLetter(token[0]) && token[0] != '_') return false;
            for (int i = 1; i < token.Length; i++)
                if (!char.IsLetterOrDigit(token[i]) && token[i] != '_') return false;
            return true;
        }
    }
}

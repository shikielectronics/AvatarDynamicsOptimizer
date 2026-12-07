using System;
using System.Collections.Generic;

namespace SHIKI.AvatarOptimization
{
    internal static class OptimizationNameTokens
    {
        internal static bool ContainsAny(string name, params string[] terms)
        {
            if (string.IsNullOrEmpty(name) || terms == null) return false;
            var nameTokens = Tokenize(name);
            foreach (var term in terms)
            {
                var termTokens = Tokenize(term);
                if (termTokens.Count == 0 || termTokens.Count > nameTokens.Count) continue;
                for (int start = 0; start <= nameTokens.Count - termTokens.Count; start++)
                {
                    bool matches = true;
                    for (int offset = 0; offset < termTokens.Count; offset++)
                    {
                        if (!string.Equals(nameTokens[start + offset], termTokens[offset], StringComparison.OrdinalIgnoreCase))
                        {
                            matches = false;
                            break;
                        }
                    }
                    if (matches) return true;
                }
            }
            return false;
        }

        private static List<string> Tokenize(string value)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(value)) return result;
            var token = new System.Text.StringBuilder();
            for (int i = 0; i < value.Length; i++)
            {
                char current = value[i];
                if (!char.IsLetter(current))
                {
                    AddToken(result, token);
                    continue;
                }

                if (token.Length > 0 && char.IsUpper(current))
                {
                    char previous = value[i - 1];
                    bool lowerToUpper = char.IsLower(previous);
                    bool acronymToWord = char.IsUpper(previous) && i + 1 < value.Length && char.IsLower(value[i + 1]);
                    if (lowerToUpper || acronymToWord) AddToken(result, token);
                }
                token.Append(char.ToLowerInvariant(current));
            }
            AddToken(result, token);
            return result;
        }

        private static void AddToken(List<string> result, System.Text.StringBuilder token)
        {
            if (token.Length == 0) return;
            result.Add(token.ToString());
            token.Length = 0;
        }
    }
}

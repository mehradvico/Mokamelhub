using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Application.Services.ProductSrvs.ProductSrv
{
    internal static class AdminProductSearchMatcher
    {
        public static string[] Terms(string value) => Normalize(value)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        public static bool Matches(string[] terms, string name, string label)
        {
            var text = Normalize($"{name} {label}");
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            return terms.All(term =>
                text.Contains(term, StringComparison.Ordinal) ||
                words.Any(word => term.Length >= 3 &&
                    EditDistanceWithin(term, word, term.Length >= 8 ? 2 : 1)));
        }

        private static string Normalize(string value)
        {
            var normalized = (value ?? string.Empty).Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            var result = new StringBuilder(normalized.Length);
            var lastWasSpace = true;
            foreach (var character in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                    continue;

                var letter = character switch
                {
                    'ي' or 'ى' => 'ی',
                    'ك' => 'ک',
                    'ة' => 'ه',
                    _ => character
                };
                if (char.IsLetterOrDigit(letter))
                {
                    result.Append(letter);
                    lastWasSpace = false;
                }
                else if (!lastWasSpace)
                {
                    result.Append(' ');
                    lastWasSpace = true;
                }
            }
            return result.ToString().Trim();
        }

        private static bool EditDistanceWithin(string left, string right, int limit)
        {
            if (Math.Abs(left.Length - right.Length) > limit) return false;
            var distances = new int[left.Length + 1, right.Length + 1];
            for (var i = 0; i <= left.Length; i++) distances[i, 0] = i;
            for (var j = 0; j <= right.Length; j++) distances[0, j] = j;

            for (var i = 1; i <= left.Length; i++)
            {
                for (var j = 1; j <= right.Length; j++)
                {
                    var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                    var best = Math.Min(
                        Math.Min(distances[i - 1, j] + 1, distances[i, j - 1] + 1),
                        distances[i - 1, j - 1] + cost);
                    if (i > 1 && j > 1 && left[i - 1] == right[j - 2] && left[i - 2] == right[j - 1])
                        best = Math.Min(best, distances[i - 2, j - 2] + 1);
                    distances[i, j] = best;
                }
            }
            return distances[left.Length, right.Length] <= limit;
        }
    }
}

namespace RNTRCDigital.Models;

public sealed record CooperadoRequest(string Document, string ExpectedName, OperationType OperationType)
{
    public string OperationLabel => OperationType == OperationType.Include ? "Inclusão de cooperado" : "Exclusão de cooperado";
    public static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());
    public static bool NamesAreSimilar(string expected, string actual)
    {
        static string[] Tokens(string value) => new string(value.Normalize(System.Text.NormalizationForm.FormD)
                .Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) !=
                                    System.Globalization.UnicodeCategory.NonSpacingMark)
                .Select(character => char.IsLetterOrDigit(character) ? char.ToUpperInvariant(character) : ' ')
                .ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length > 1)
            .ToArray();
        var expectedTokens = Tokens(expected);
        var actualTokens = Tokens(actual);
        if (expectedTokens.Length == 0 || actualTokens.Length == 0) return false;
        var common = expectedTokens.Count(token => actualTokens.Contains(token, StringComparer.Ordinal));
        var shorter = Math.Min(expectedTokens.Length, actualTokens.Length);
        var required = shorter == 1 ? 1 : Math.Max(2, (int)Math.Ceiling(shorter * 0.6));
        return common >= required;
    }
    public static bool IsValidDocument(string value)
    {
        var digits = Digits(value);
        if (digits.Length is not (11 or 14) || digits.Distinct().Count() == 1) return false;
        var numbers = digits.Select(c => c - '0').ToArray();
        for (var pass = 0; pass < 2; pass++)
        {
            var length = numbers.Length - 2 + pass;
            var sum = 0;
            for (var index = 0; index < length; index++)
            {
                var weight = numbers.Length == 11 ? length + 1 - index : (length - 1 - index) % 8 + 2;
                sum += numbers[index] * weight;
            }
            var check = sum % 11 < 2 ? 0 : 11 - sum % 11;
            if (numbers[length] != check) return false;
        }
        return true;
    }
}

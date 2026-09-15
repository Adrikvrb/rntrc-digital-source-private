namespace RNTRCDigital.Models;

public sealed record CooperadoRequest(string Document, string ExpectedName, OperationType OperationType)
{
    public string OperationLabel => OperationType == OperationType.Include ? "Inclusão de cooperado" : "Exclusão de cooperado";
    public static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());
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

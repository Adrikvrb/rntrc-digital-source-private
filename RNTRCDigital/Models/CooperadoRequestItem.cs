using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace RNTRCDigital.Models;

public sealed class CooperadoRequestItem : INotifyPropertyChanged
{
    private string _document = "";
    private string _expectedName = "";

    public CooperadoRequestItem(OperationType operationType) => OperationType = operationType;

    public OperationType OperationType { get; }
    public string OperationBadge => OperationType == OperationType.Include ? "INCLUIR" : "EXCLUIR";
    public string Document
    {
        get => _document;
        set
        {
            var formatted = FormatDocumentInput(value);
            if (_document == formatted) return;
            _document = formatted;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsValid));
            OnPropertyChanged(nameof(HasDocumentValue));
            OnPropertyChanged(nameof(IsDocumentValid));
            OnPropertyChanged(nameof(DocumentHint));
        }
    }
    public string ExpectedName
    {
        get => _expectedName;
        set
        {
            var normalized = (value?.TrimStart() ?? "")
                .ToUpper(CultureInfo.GetCultureInfo("pt-BR"));
            if (_expectedName == normalized) return;
            _expectedName = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsValid));
        }
    }
    public bool HasDocumentValue => CooperadoRequest.Digits(Document).Length > 0;
    public bool IsDocumentValid => CooperadoRequest.IsValidDocument(Document);
    public bool IsValid => IsDocumentValid && !string.IsNullOrWhiteSpace(ExpectedName);
    public string DocumentHint => CooperadoRequest.Digits(Document).Length switch
    {
        11 when CooperadoRequest.IsValidDocument(Document) => "CPF válido",
        14 when CooperadoRequest.IsValidDocument(Document) => "CNPJ válido",
        0 => "CPF ou CNPJ",
        _ => "Documento incompleto ou inválido"
    };
    public CooperadoRequest ToRequest() => new(
        CooperadoRequest.Digits(Document), ExpectedName.Trim(), OperationType);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static string FormatDocumentInput(string? value)
    {
        var digits = CooperadoRequest.Digits(value ?? "");
        if (digits.Length > 14) digits = digits[..14];
        if (digits.Length <= 11)
        {
            var result = digits;
            if (result.Length > 3) result = result.Insert(3, ".");
            if (result.Length > 7) result = result.Insert(7, ".");
            if (result.Length > 11) result = result.Insert(11, "-");
            return result;
        }
        var cnpj = digits.Insert(2, ".").Insert(6, ".").Insert(10, "/");
        if (cnpj.Length > 15) cnpj = cnpj.Insert(15, "-");
        return cnpj;
    }
}

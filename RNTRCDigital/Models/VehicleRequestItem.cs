using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace RNTRCDigital.Models;

public sealed class VehicleRequestItem : INotifyPropertyChanged
{
    private static readonly Regex PlatePattern = new("^[A-Z]{3}(?:[0-9]{4}|[0-9][A-Z][0-9]{2})$");
    private string _plate = string.Empty;
    private string _renavam = string.Empty;

    public VehicleRequestItem(OperationType operationType)
    {
        OperationType = operationType;
    }

    public OperationType OperationType { get; }
    public string OperationLabel => OperationType == OperationType.Include ? "INCLUIR" : "EXCLUIR";

    internal string CatalogAutoFilledPlate { get; set; } = string.Empty;
    internal string CatalogAutoFilledRenavam { get; set; } = string.Empty;

    public string Plate
    {
        get => _plate;
        set
        {
            var normalized = Regex.Replace(value?.ToUpperInvariant() ?? string.Empty, "[^A-Z0-9]", string.Empty);
            if (normalized.Length > 7)
            {
                normalized = normalized[..7];
            }

            if (_plate == normalized)
            {
                return;
            }

            _plate = normalized;
            NotifyValidationChanged();
        }
    }

    public string Renavam
    {
        get => _renavam;
        set
        {
            var normalized = Regex.Replace(value ?? string.Empty, "[^0-9]", string.Empty);
            if (normalized.Length > 11)
            {
                normalized = normalized[..11];
            }

            if (_renavam == normalized)
            {
                return;
            }

            _renavam = normalized;
            NotifyValidationChanged();
        }
    }

    public bool HasPlateValue => Plate.Length > 0;
    public bool HasRenavamValue => Renavam.Length > 0;
    public bool IsPlateValid => PlatePattern.IsMatch(Plate);
    public bool IsRenavamValid => Renavam.Length == 11;
    public bool IsValid => IsPlateValid && IsRenavamValid;

    public string PlateHint => !HasPlateValue
        ? "Antiga ou Mercosul"
        : IsPlateValid ? "Formato reconhecido" : "Confira a placa";

    public string RenavamHint => !HasRenavamValue
        ? "11 dígitos"
        : IsRenavamValid ? "Formato reconhecido" : "Informe os 11 dígitos";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void NotifyValidationChanged()
    {
        OnPropertyChanged(nameof(Plate));
        OnPropertyChanged(nameof(Renavam));
        OnPropertyChanged(nameof(HasPlateValue));
        OnPropertyChanged(nameof(HasRenavamValue));
        OnPropertyChanged(nameof(IsPlateValid));
        OnPropertyChanged(nameof(IsRenavamValid));
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(PlateHint));
        OnPropertyChanged(nameof(RenavamHint));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

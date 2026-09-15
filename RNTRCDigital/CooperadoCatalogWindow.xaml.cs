using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using RNTRCDigital.Models;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class CooperadoCatalogWindow : Window
{
    private readonly CooperadoCatalogSnapshot _snapshot;
    private readonly ICollectionView _view;

    public CooperadoCatalogWindow(CooperadoCatalogSnapshot snapshot)
    {
        InitializeComponent();
        _snapshot = snapshot;
        var rows = snapshot.Items
            .Select(item => new CooperadoCatalogRow(item))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Document, StringComparer.Ordinal)
            .ToArray();
        _view = CollectionViewSource.GetDefaultView(rows);
        _view.Filter = MatchesSearch;
        CooperadosGrid.ItemsSource = _view;
        TotalText.Text = $"{rows.Length} COOPERADO(S)";
        SnapshotDetailsText.Text =
            $"Fotografia de {snapshot.CapturedAtUtc.ToLocalTime():dd/MM/yyyy 'às' HH:mm} • " +
            $"{snapshot.GovUserName} • {snapshot.ComputerName}";
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _view?.Refresh();
    }

    private bool MatchesSearch(object value)
    {
        if (value is not CooperadoCatalogRow row)
        {
            return false;
        }

        var search = SearchTextBox.Text.Trim();
        if (search.Length == 0)
        {
            return true;
        }

        var comparison = CultureInfo.CurrentCulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        var digits = CooperadoRequest.Digits(search);
        return comparison.IndexOf(row.Name, search, options) >= 0 ||
               comparison.IndexOf(row.Details, search, options) >= 0 ||
               (digits.Length > 0 && row.Document.Contains(digits, StringComparison.Ordinal));
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar base de cooperados",
            Filter = "Arquivo CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
            AddExtension = true,
            FileName = $"Cooperados-RNTRC-{_snapshot.CapturedAtUtc.ToLocalTime():yyyyMMdd-HHmm}.csv"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var builder = new StringBuilder();
            builder.AppendLine("CPF/CNPJ;Nome/Razão Social;Data de nascimento;Data de vínculo;Detalhes;Fotografia");
            foreach (var item in _snapshot.Items)
            {
                builder.Append(Csv(FormatDocument(item.Document))).Append(';')
                    .Append(Csv(item.Name)).Append(';')
                    .Append(Csv(item.BirthDate)).Append(';')
                    .Append(Csv(item.LinkedAt)).Append(';')
                    .Append(Csv(item.Details)).Append(';')
                    .Append(Csv(_snapshot.CapturedAtUtc.ToLocalTime().ToString(
                        "dd/MM/yyyy HH:mm",
                        CultureInfo.GetCultureInfo("pt-BR"))))
                    .AppendLine();
            }

            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            MessageBox.Show(
                this,
                $"Relatório com {_snapshot.Items.Count} cooperado(s) exportado com sucesso.",
                "CSV gerado",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "Não foi possível gerar o CSV: " + SafeError.Message(ex),
                "Falha na exportação",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private static string Csv(string? value) =>
        "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";

    private static string FormatDocument(string value)
    {
        var digits = CooperadoRequest.Digits(value);
        return digits.Length switch
        {
            11 => Convert.ToUInt64(digits).ToString(@"000\.000\.000\-00", CultureInfo.InvariantCulture),
            14 => Convert.ToUInt64(digits).ToString(@"00\.000\.000\/0000\-00", CultureInfo.InvariantCulture),
            _ => value
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class CooperadoCatalogRow(CooperadoCatalogEntry item)
    {
        public string Document { get; } = item.Document;
        public string FormattedDocument { get; } = FormatDocument(item.Document);
        public string Name { get; } = item.Name;
        public string BirthDate { get; } = item.BirthDate;
        public string LinkedAt { get; } = item.LinkedAt;
        public string Details { get; } = item.Details;
    }
}

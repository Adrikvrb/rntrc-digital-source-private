using System.Windows;
using RNTRCDigital.Models;

namespace RNTRCDigital;

public partial class CooperadoRequestWindow : Window
{
    private readonly OperationType _operationType;

    public CooperadoRequest? Request { get; private set; }

    public CooperadoRequestWindow(OperationType operationType)
    {
        InitializeComponent();
        _operationType = operationType;
        var inclusion = operationType == OperationType.Include;
        Title = inclusion ? "Incluir cooperado" : "Excluir cooperado";
        HeadingText.Text = inclusion ? "Incluir cooperado" : "Excluir cooperado";
        ContinueButton.Content = inclusion ? "Preparar inclusão" : "Preparar exclusão";
        Loaded += (_, _) => DocumentTextBox.Focus();
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        var document = CooperadoRequest.Digits(DocumentTextBox.Text);
        var expectedName = NameTextBox.Text.Trim();
        if (!CooperadoRequest.IsValidDocument(document))
        {
            ValidationText.Text = "Informe um CPF ou CNPJ válido.";
            DocumentTextBox.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(expectedName))
        {
            ValidationText.Text = "Informe o nome completo ou a razão social do cooperado.";
            NameTextBox.Focus();
            return;
        }

        Request = new CooperadoRequest(document, expectedName, _operationType);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}

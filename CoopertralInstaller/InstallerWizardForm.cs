using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace CoopertralInstaller;

internal sealed record InstallerRunContext(
    bool RepairMode,
    int? CallerProcessId,
    string Version,
    string LogPath);

internal sealed record InstallerProgressInfo(
    int Percent,
    string Title,
    string Detail);

internal sealed record InstallerOutcome(
    bool Succeeded,
    string Message,
    string LogPath,
    bool OneDriveAvailable,
    string? Warning = null);

internal sealed class InstallerWizardForm : Form
{
    private enum WizardPage
    {
        Welcome,
        Requirements,
        Destination,
        Ready,
        Installing,
        Finish
    }

    private static readonly Color Charcoal = Color.FromArgb(41, 42, 44);
    private static readonly Color Muted = Color.FromArgb(103, 106, 111);
    private static readonly Color Yellow = Color.FromArgb(241, 229, 29);
    private static readonly Color Canvas = Color.FromArgb(245, 245, 241);
    private static readonly Color Success = Color.FromArgb(46, 125, 91);
    private static readonly Color Warning = Color.FromArgb(162, 105, 0);
    private static readonly Color Danger = Color.FromArgb(184, 74, 74);

    private readonly InstallerRunContext _context;
    private readonly Panel _contentPanel = new();
    private readonly Label _stepLabel = new();
    private readonly Button _backButton = new();
    private readonly Button _nextButton = new();
    private readonly Button _cancelButton = new();
    private WizardPage _page;
    private CheckBox? _oneDriveCheck;
    private CheckBox? _desktopShortcutCheck;
    private CheckBox? _launchCheck;
    private ProgressBar? _progressBar;
    private Label? _progressTitle;
    private Label? _progressDetail;
    private bool _installOneDrive;
    private bool _installing;
    private InstallerOutcome? _outcome;

    public int ExitCode { get; private set; }

    public InstallerWizardForm(InstallerRunContext context)
    {
        _context = context;
        Text = context.RepairMode
            ? "Reparar Coopertral RNTRC Digital"
            : "Instalar Coopertral RNTRC Digital";
        ClientSize = new Size(760, 520);
        MinimumSize = MaximumSize = new Size(776, 559);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        BackColor = Canvas;
        Font = new Font("Segoe UI", 9F);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
            // O ícone não é obrigatório para concluir a instalação.
        }

        BuildShell();
        FormClosing += OnFormClosing;
        ShowPage(WizardPage.Welcome);
    }

    private void BuildShell()
    {
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 96,
            BackColor = Charcoal
        };
        Controls.Add(header);

        var iconBox = new PictureBox
        {
            Location = new Point(28, 20),
            Size = new Size(56, 56),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White
        };
        if (Icon is not null)
        {
            iconBox.Image = Icon.ToBitmap();
        }
        header.Controls.Add(iconBox);

        header.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(104, 22),
            Size = new Size(450, 30),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 16F, FontStyle.Bold),
            Text = "Coopertral RNTRC Digital"
        });
        header.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(105, 55),
            Size = new Size(470, 22),
            ForeColor = Color.FromArgb(210, 210, 207),
            Text = _context.RepairMode
                ? "Assistente de reparação da instalação"
                : "Assistente de instalação"
        });

        _stepLabel.AutoSize = false;
        _stepLabel.Location = new Point(585, 37);
        _stepLabel.Size = new Size(145, 22);
        _stepLabel.TextAlign = ContentAlignment.MiddleRight;
        _stepLabel.ForeColor = Color.FromArgb(210, 210, 207);
        header.Controls.Add(_stepLabel);

        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 72,
            BackColor = Color.White
        };
        footer.Paint += (_, e) =>
            e.Graphics.DrawLine(Pens.Gainsboro, 0, 0, footer.Width, 0);
        Controls.Add(footer);

        ConfigureButton(_backButton, "VOLTAR", new Point(394, 18), Color.White, Charcoal);
        ConfigureButton(_nextButton, "PRÓXIMO", new Point(506, 18), Yellow, Charcoal);
        ConfigureButton(_cancelButton, "CANCELAR", new Point(618, 18), Color.White, Charcoal);
        _backButton.Click += (_, _) => MoveBack();
        _nextButton.Click += async (_, _) => await MoveNextAsync();
        _cancelButton.Click += (_, _) => Close();
        footer.Controls.AddRange([_backButton, _nextButton, _cancelButton]);

        _contentPanel.Location = new Point(0, 96);
        _contentPanel.Size = new Size(760, 352);
        _contentPanel.Anchor = AnchorStyles.Top |
            AnchorStyles.Bottom |
            AnchorStyles.Left |
            AnchorStyles.Right;
        _contentPanel.BackColor = Canvas;
        _contentPanel.Padding = new Padding(38, 30, 38, 24);
        Controls.Add(_contentPanel);
    }

    private static void ConfigureButton(
        Button button,
        string text,
        Point location,
        Color background,
        Color foreground)
    {
        button.Text = text;
        button.Location = location;
        button.Size = new Size(102, 36);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(205, 206, 201);
        button.FlatAppearance.BorderSize = background == Color.White ? 1 : 0;
        button.BackColor = background;
        button.ForeColor = foreground;
        button.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        button.Cursor = Cursors.Hand;
    }

    private void ShowPage(WizardPage page)
    {
        _page = page;
        _contentPanel.SuspendLayout();
        _contentPanel.Controls.Clear();

        switch (page)
        {
            case WizardPage.Welcome:
                RenderWelcome();
                break;
            case WizardPage.Requirements:
                RenderRequirements();
                break;
            case WizardPage.Destination:
                RenderDestination();
                break;
            case WizardPage.Ready:
                RenderReady();
                break;
            case WizardPage.Installing:
                RenderInstalling();
                break;
            case WizardPage.Finish:
                RenderFinish();
                break;
        }

        UpdateNavigation();
        _contentPanel.ResumeLayout();
    }

    private void RenderWelcome()
    {
        AddHeading(_context.RepairMode
            ? "Reparar a instalação"
            : "Bem-vindo ao instalador");
        AddParagraph(
            _context.RepairMode
                ? "Este assistente substituirá os arquivos do aplicativo e preservará o histórico compartilhado, as configurações e os dados do OneDrive."
                : "Este assistente instalará o Coopertral RNTRC Digital e preparará os componentes necessários para o funcionamento e as atualizações automáticas.",
            62,
            660,
            68);

        AddInfoCard(
            "O que será preparado",
            "• Aplicativo completo com o .NET necessário incorporado\n" +
            "• Atualizações automáticas pelo canal oficial da Coopertral\n" +
            "• Integração com o OneDrive para o histórico compartilhado\n" +
            "• Atalho no menu Iniciar e opção de atalho na área de trabalho",
            150,
            660,
            142);
    }

    private void RenderRequirements()
    {
        AddHeading("Verificação do computador");
        var oneDriveAvailable = Program.IsOneDriveAvailable();
        AddStatusRow(
            "Microsoft OneDrive",
            oneDriveAvailable ? "INSTALADO" : "NÃO ENCONTRADO",
            oneDriveAvailable ? Success : Warning,
            66);

        AddParagraph(
            oneDriveAvailable
                ? "O OneDrive já está disponível. Na primeira abertura, o programa confirmará o vínculo com a pasta compartilhada."
                : "Uma cópia oficial e assinada do OneDrive acompanha este instalador. Se autorizado abaixo, ela será instalada sem depender de um novo download nesta máquina.",
            108,
            660,
            62);

        _oneDriveCheck = new CheckBox
        {
            AutoSize = false,
            Location = new Point(8, 185),
            Size = new Size(650, 30),
            Text = oneDriveAvailable
                ? "OneDrive já instalado — nenhuma ação necessária"
                : "Instalar o Microsoft OneDrive incluído neste pacote",
            Checked = oneDriveAvailable || _installOneDrive,
            Enabled = !oneDriveAvailable,
            ForeColor = Charcoal
        };
        if (!oneDriveAvailable && !_installOneDrive)
        {
            _oneDriveCheck.Checked = true;
        }
        _contentPanel.Controls.Add(_oneDriveCheck);

        if (!oneDriveAvailable)
        {
            var assistanceButton = new Button();
            ConfigureButton(
                assistanceButton,
                "ASSISTÊNCIA RÁPIDA",
                new Point(8, 232),
                Color.White,
                Charcoal);
            assistanceButton.Size = new Size(168, 36);
            assistanceButton.Click += (_, _) =>
            {
                try
                {
                    Program.OpenQuickAssist();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        this,
                        ex.Message,
                        "Assistência Rápida",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            };
            _contentPanel.Controls.Add(assistanceButton);
        }
    }

    private void RenderDestination()
    {
        AddHeading("Local e modo de instalação");
        AddParagraph(
            "A instalação será feita somente para o usuário atual. Esse local fixo permite que as atualizações e o reparo funcionem sem solicitar privilégios de administrador.",
            62,
            660,
            50);

        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(8, 130),
            Size = new Size(650, 22),
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Text = "Pasta do aplicativo"
        });
        _contentPanel.Controls.Add(new TextBox
        {
            Location = new Point(8, 158),
            Size = new Size(650, 27),
            ReadOnly = true,
            BackColor = Color.White,
            Text = Program.InstallationRoot
        });

        AddInfoCard(
            "Dados preservados",
            "O histórico e as bases compartilhadas permanecem na pasta do OneDrive. " +
            "Reparar ou atualizar o programa não exclui esses dados.",
            215,
            660,
            82);
    }

    private void RenderReady()
    {
        AddHeading(_context.RepairMode
            ? "Pronto para reparar"
            : "Pronto para instalar");
        AddParagraph(
            "Revise o resumo abaixo. Clique em Instalar para começar.",
            62,
            660,
            34);

        var oneDriveAction = Program.IsOneDriveAvailable()
            ? "OneDrive: já instalado"
            : _installOneDrive
                ? "OneDrive: instalar a cópia oficial incluída"
                : "OneDrive: concluir posteriormente";
        AddInfoCard(
            "Resumo",
            $"Versão: {_context.Version}\n" +
            $"Modo: {(_context.RepairMode ? "reparação completa" : "nova instalação")}\n" +
            $"Destino: {Program.InstallationRoot}\n" +
            oneDriveAction,
            122,
            660,
            142);
    }

    private void RenderInstalling()
    {
        AddHeading(_context.RepairMode
            ? "Reparando o aplicativo"
            : "Instalando o aplicativo");

        _progressTitle = new Label
        {
            AutoSize = false,
            Location = new Point(8, 84),
            Size = new Size(650, 28),
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            ForeColor = Charcoal,
            Text = "Preparando..."
        };
        _progressDetail = new Label
        {
            AutoSize = false,
            Location = new Point(8, 118),
            Size = new Size(650, 52),
            ForeColor = Muted,
            Text = "Aguarde enquanto o assistente prepara os arquivos."
        };
        _progressBar = new ProgressBar
        {
            Location = new Point(8, 188),
            Size = new Size(650, 20),
            Minimum = 0,
            Maximum = 100,
            Style = ProgressBarStyle.Continuous
        };
        _contentPanel.Controls.AddRange([_progressTitle, _progressDetail, _progressBar]);

        AddParagraph(
            "Não feche o computador durante esta etapa. O OneDrive pode ser pausado temporariamente durante uma reparação e será aberto novamente ao terminar.",
            238,
            650,
            52);
    }

    private void RenderFinish()
    {
        var succeeded = _outcome?.Succeeded == true;
        AddHeading(succeeded
            ? (_context.RepairMode ? "Reparação concluída" : "Instalação concluída")
            : "Não foi possível concluir",
            succeeded ? Success : Danger);
        AddParagraph(
            _outcome?.Message ?? "O assistente foi encerrado sem um resultado.",
            62,
            660,
            64);

        if (succeeded)
        {
            _desktopShortcutCheck = new CheckBox
            {
                AutoSize = false,
                Location = new Point(8, 146),
                Size = new Size(650, 28),
                Checked = true,
                Text = "Criar um atalho na área de trabalho"
            };
            _launchCheck = new CheckBox
            {
                AutoSize = false,
                Location = new Point(8, 181),
                Size = new Size(650, 28),
                Checked = true,
                Text = "Abrir o Coopertral RNTRC Digital ao concluir"
            };
            _contentPanel.Controls.AddRange([_desktopShortcutCheck, _launchCheck]);

            if (!string.IsNullOrWhiteSpace(_outcome?.Warning))
            {
                AddColoredMessage(_outcome.Warning!, Warning, 230, 650, 58);
            }

            if (_outcome?.OneDriveAvailable == false)
            {
                var assistanceButton = new Button();
                ConfigureButton(
                    assistanceButton,
                    "ABRIR ASSISTÊNCIA RÁPIDA",
                    new Point(8, 302),
                    Color.White,
                    Charcoal);
                assistanceButton.Size = new Size(205, 36);
                assistanceButton.Click += (_, _) => Program.OpenQuickAssist();
                _contentPanel.Controls.Add(assistanceButton);
            }
        }
        else
        {
            AddColoredMessage(
                $"O relatório técnico foi salvo em:\n{_outcome?.LogPath ?? _context.LogPath}",
                Danger,
                160,
                650,
                72);
        }
    }

    private void AddHeading(string text, Color? color = null)
    {
        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(8, 6),
            Size = new Size(670, 42),
            Font = new Font("Segoe UI", 19F, FontStyle.Bold),
            ForeColor = color ?? Charcoal,
            Text = text
        });
    }

    private void AddParagraph(string text, int top, int width, int height)
    {
        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(8, top),
            Size = new Size(width, height),
            ForeColor = Muted,
            Text = text
        });
    }

    private void AddInfoCard(string title, string text, int top, int width, int height)
    {
        var card = new Panel
        {
            Location = new Point(8, top),
            Size = new Size(width, height),
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        card.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(16, 13),
            Size = new Size(width - 34, 22),
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            ForeColor = Charcoal,
            Text = title
        });
        card.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(16, 39),
            Size = new Size(width - 34, height - 48),
            ForeColor = Muted,
            Text = text
        });
        _contentPanel.Controls.Add(card);
    }

    private void AddStatusRow(string title, string status, Color color, int top)
    {
        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(8, top),
            Size = new Size(400, 27),
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            ForeColor = Charcoal,
            Text = title
        });
        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(500, top),
            Size = new Size(158, 27),
            TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            ForeColor = color,
            Text = status
        });
    }

    private void AddColoredMessage(string text, Color color, int top, int width, int height)
    {
        _contentPanel.Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(8, top),
            Size = new Size(width, height),
            ForeColor = color,
            Text = text
        });
    }

    private void UpdateNavigation()
    {
        _backButton.Enabled = _page is WizardPage.Requirements or WizardPage.Destination or WizardPage.Ready;
        _backButton.Visible = _page is not WizardPage.Installing and not WizardPage.Finish;
        _cancelButton.Enabled = !_installing;
        _cancelButton.Visible = _page is not WizardPage.Installing and not WizardPage.Finish;
        _nextButton.Enabled = !_installing;
        _nextButton.Visible = _page is not WizardPage.Installing;
        _nextButton.Text = _page switch
        {
            WizardPage.Ready => "INSTALAR",
            WizardPage.Finish => _outcome?.Succeeded == true ? "CONCLUIR" : "FECHAR",
            _ => "PRÓXIMO"
        };
        _stepLabel.Text = _page switch
        {
            WizardPage.Welcome => "ETAPA 1 DE 4",
            WizardPage.Requirements => "ETAPA 2 DE 4",
            WizardPage.Destination => "ETAPA 3 DE 4",
            WizardPage.Ready => "ETAPA 4 DE 4",
            WizardPage.Installing => "INSTALANDO",
            WizardPage.Finish => "CONCLUÍDO",
            _ => string.Empty
        };
    }

    private void MoveBack()
    {
        ShowPage(_page switch
        {
            WizardPage.Requirements => WizardPage.Welcome,
            WizardPage.Destination => WizardPage.Requirements,
            WizardPage.Ready => WizardPage.Destination,
            _ => _page
        });
    }

    private async Task MoveNextAsync()
    {
        switch (_page)
        {
            case WizardPage.Welcome:
                ShowPage(WizardPage.Requirements);
                break;
            case WizardPage.Requirements:
                _installOneDrive = _oneDriveCheck?.Checked == true &&
                    !Program.IsOneDriveAvailable();
                ShowPage(WizardPage.Destination);
                break;
            case WizardPage.Destination:
                ShowPage(WizardPage.Ready);
                break;
            case WizardPage.Ready:
                await StartInstallationAsync();
                break;
            case WizardPage.Finish:
                CompleteAndClose();
                break;
        }
    }

    private async Task StartInstallationAsync()
    {
        _installing = true;
        ShowPage(WizardPage.Installing);
        var progress = new Progress<InstallerProgressInfo>(UpdateProgress);
        _outcome = await Program.RunInstallationAsync(
            _context,
            _installOneDrive,
            progress);
        _installing = false;
        ExitCode = _outcome.Succeeded ? 0 : 1;
        ShowPage(WizardPage.Finish);
    }

    private void UpdateProgress(InstallerProgressInfo progress)
    {
        if (_progressBar is not null)
        {
            _progressBar.Value = Math.Clamp(progress.Percent, 0, 100);
        }
        if (_progressTitle is not null)
        {
            _progressTitle.Text = progress.Title;
        }
        if (_progressDetail is not null)
        {
            _progressDetail.Text = progress.Detail;
        }
    }

    private void CompleteAndClose()
    {
        if (_outcome?.Succeeded == true)
        {
            try
            {
                Program.ConfigureDesktopShortcut(_desktopShortcutCheck?.Checked == true);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "O programa foi instalado, mas o atalho não pôde ser configurado:\n\n" + ex.Message,
                    "Atalho da área de trabalho",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }

            if (_launchCheck?.Checked == true)
            {
                try
                {
                    Program.LaunchInstalledApplication();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        this,
                        "O programa foi instalado, mas não pôde ser aberto automaticamente:\n\n" + ex.Message,
                        "Coopertral RNTRC Digital",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }

        Close();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_installing)
        {
            e.Cancel = true;
            System.Media.SystemSounds.Exclamation.Play();
        }
    }
}

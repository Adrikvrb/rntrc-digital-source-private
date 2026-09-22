param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Versao
)

$ErrorActionPreference = 'Stop'

$raizProjeto = $PSScriptRoot
$setupAplicativo = Join-Path $raizProjeto 'releases\Coopertral.RNTRCDigital-win-Setup.exe'
$projetoInstalador = Join-Path $raizProjeto 'CoopertralInstaller\CoopertralInstaller.csproj'
$pastaDestino = Join-Path $raizProjeto "artifacts\reinstall-$Versao"
$reinstalador = Join-Path $pastaDestino 'Reinstalar-Coopertral-RNTRC.exe'

if (-not (Test-Path -LiteralPath $setupAplicativo -PathType Leaf)) {
    throw "O setup do aplicativo não foi encontrado. Gere primeiro a versão $Versao com Publicar-Atualizacao.ps1 -SomenteGerar."
}

$versaoSetup = (Get-Item -LiteralPath $setupAplicativo).VersionInfo.ProductVersion
if (-not $versaoSetup.StartsWith($Versao, [StringComparison]::OrdinalIgnoreCase)) {
    throw "O setup disponível é da versão $versaoSetup, não da versão $Versao. Gere primeiro o pacote correto."
}

dotnet publish $projetoInstalador `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:PublishTrimmed=true `
    -p:ReinstallPackage=true `
    -p:Version=$Versao `
    "-p:EmbeddedAppSetup=$setupAplicativo" `
    -o $pastaDestino
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $reinstalador -PathType Leaf)) {
    throw 'Não foi possível gerar o reinstalador.'
}

$hash = (Get-FileHash -LiteralPath $reinstalador -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$reinstalador.sha256" `
    -Value "$hash  Reinstalar-Coopertral-RNTRC.exe" -Encoding ASCII

@"
REINSTALAÇÃO DO COOPERTRAL RNTRC DIGITAL — VERSÃO $Versao

1. Copie Reinstalar-Coopertral-RNTRC.exe para o computador afetado.
2. Entre no mesmo usuário do Windows que utiliza o programa.
3. Dê dois cliques no arquivo e confirme a reinstalação.
4. Aguarde a mensagem de conclusão e abra o Coopertral RNTRC Digital.

O instalador fecha temporariamente o aplicativo e o OneDrive, substitui somente
a instalação local e preserva os arquivos compartilhados do OneDrive.
Se houver falha, o relatório técnico ficará em:
%LOCALAPPDATA%\Coopertral\RNTRCDigital\InstallerLogs
"@ | Set-Content -LiteralPath (Join-Path $pastaDestino 'LEIA-ME-Reinstalacao.txt') -Encoding UTF8

Write-Host "Reinstalador da versão $Versao pronto: $reinstalador" -ForegroundColor Green
Write-Host "SHA-256: $hash"
Write-Host 'Nenhum arquivo foi enviado ao GitHub.'

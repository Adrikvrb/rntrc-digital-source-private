param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Versao,

    [switch]$SomenteGerar
)

$ErrorActionPreference = 'Stop'

$raizProjeto = $PSScriptRoot
$arquivoProjeto = Join-Path $raizProjeto 'RNTRCDigital\RNTRCDigital.csproj'
$pastaPublicacao = Join-Path $raizProjeto "artifacts\publish-$Versao"
$pastaReleases = Join-Path $raizProjeto 'releases'
$arquivoOrigem = Join-Path $pastaPublicacao 'update-source.txt'
$projetoInstalador = Join-Path $raizProjeto 'CoopertralInstaller\CoopertralInstaller.csproj'
$iconeAplicativo = Join-Path $raizProjeto 'RNTRCDigital\Assets\CoopertralAppIcon.ico'
$pastaInstalador = Join-Path $raizProjeto "artifacts\installer-$Versao"
$repositorioGitHub = 'https://github.com/Adrikvrb/coopertral-rntrc-releases'
$repositorioGitHubNome = 'Adrikvrb/coopertral-rntrc-releases'
$origemAtualizacoes = "$repositorioGitHub/releases/latest/download"
$arquivoCatalogo = Join-Path $pastaReleases 'releases.win.json'
$pacoteCompleto = Join-Path $pastaReleases "Coopertral.RNTRCDigital-$Versao-full.nupkg"
$setupVelopack = Join-Path $pastaReleases 'Coopertral.RNTRCDigital-win-Setup.exe'
$instaladorFinal = Join-Path $pastaReleases 'Instalar-Coopertral-RNTRC.exe'
$checksumInstalador = "$instaladorFinal.sha256"

$versaoMaisRecenteNoCatalogo = $null
if (Test-Path -LiteralPath $arquivoCatalogo) {
    try {
        $catalogo = Get-Content -LiteralPath $arquivoCatalogo -Raw | ConvertFrom-Json
        $versaoMaisRecenteNoCatalogo = [string]$catalogo.Assets[0].Version
    }
    catch {
        $versaoMaisRecenteNoCatalogo = $null
    }
}

$pacotesLocaisProntos = (
    $versaoMaisRecenteNoCatalogo -eq $Versao -and
    (Test-Path -LiteralPath $pacoteCompleto) -and
    (Test-Path -LiteralPath $setupVelopack) -and
    (Test-Path -LiteralPath $instaladorFinal)
)

if ($pacotesLocaisProntos) {
    Write-Host "Os pacotes locais da versão $Versao já estão prontos. Retomando somente o envio ao GitHub." -ForegroundColor Yellow
}
else {
    if (Test-Path -LiteralPath $pastaPublicacao) {
        throw "A pasta da versão $Versao já existe, mas os pacotes não estão completos. Confira o conteúdo de $pastaPublicacao antes de tentar novamente."
    }

    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao restaurar a ferramenta de empacotamento.' }

    dotnet publish $arquivoProjeto `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:Version=$Versao `
        -o $pastaPublicacao
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao publicar o aplicativo.' }

    Set-Content -LiteralPath $arquivoOrigem -Value $OrigemAtualizacoes.Trim() -Encoding UTF8

    dotnet vpk pack `
        --packId Coopertral.RNTRCDigital `
        --packVersion $Versao `
        --packDir $pastaPublicacao `
        --mainExe Coopertral.RNTRCDigital.exe `
        --packAuthors Coopertral `
        --packTitle 'Coopertral RNTRC Digital' `
        --icon $iconeAplicativo `
        --runtime win-x64 `
        --outputDir $pastaReleases
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao gerar o instalador e os pacotes de atualização.' }

    if (-not (Test-Path -LiteralPath $setupVelopack)) {
        throw 'O Velopack não gerou o instalador *-Setup.exe esperado.'
    }

    dotnet publish $projetoInstalador `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:PublishTrimmed=true `
        -p:Version=$Versao `
        "-p:EmbeddedAppSetup=$setupVelopack" `
        -o $pastaInstalador
    if ($LASTEXITCODE -ne 0) { throw 'Falha ao gerar o instalador inicial com verificação do OneDrive.' }

    Copy-Item -LiteralPath (Join-Path $pastaInstalador 'Instalar-Coopertral-RNTRC.exe') -Destination $instaladorFinal -Force
}

$hashInstalador = (Get-FileHash -LiteralPath $instaladorFinal -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath $checksumInstalador -Value "$hashInstalador  Instalar-Coopertral-RNTRC.exe" -Encoding ASCII

if ($SomenteGerar) {
    Write-Host ''
    Write-Host "Versão $Versao e novo instalador gerados localmente com sucesso." -ForegroundColor Green
    Write-Host "Instalador: $instaladorFinal"
    Write-Host "SHA-256: $hashInstalador"
    Write-Host 'Nada foi enviado ao GitHub.' -ForegroundColor Yellow
    return
}

$ghCommand = Get-Command gh -ErrorAction SilentlyContinue
$ghExecutable = if ($null -ne $ghCommand) {
    $ghCommand.Source
} else {
    Join-Path $env:LOCALAPPDATA 'Programs\GitHub CLI\bin\gh.exe'
}

if (-not (Test-Path -LiteralPath $ghExecutable)) {
    throw 'O GitHub CLI não foi encontrado. Instale-o uma vez e execute novamente este comando.'
}

$githubToken = (& $ghExecutable auth token 2>$null).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($githubToken)) {
    throw 'Este computador ainda não está autenticado no GitHub CLI. Execute gh auth login uma vez.'
}

function Get-ReleaseMetadata {
    $releaseJson = @()
    $releaseExitCode = -1
    $previousErrorActionPreference = $ErrorActionPreference
    try {
        # Uma versão nova ainda não existe no GitHub. O gh informa isso pelo stderr,
        # mas esse retorno é esperado e não deve interromper o publicador.
        $ErrorActionPreference = 'Continue'
        $releaseJson = & $ghExecutable release view "v$Versao" --repo $repositorioGitHubNome --json isDraft,assets,url 2>$null
        $releaseExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }

    if ($releaseExitCode -ne 0 -or [string]::IsNullOrWhiteSpace(($releaseJson -join ''))) {
        return $null
    }

    try {
        return ($releaseJson -join [Environment]::NewLine) | ConvertFrom-Json
    }
    catch {
        throw "O GitHub respondeu sobre a versão v$Versao, mas os dados da release não puderam ser interpretados."
    }
}

function Test-ReleaseHasAssets {
    param(
        [object]$Release,
        [string[]]$RequiredAssets
    )

    if ($null -eq $Release -or $Release.isDraft) {
        return $false
    }

    $assetNames = @($Release.assets | ForEach-Object { [string]$_.name })
    foreach ($requiredAsset in $RequiredAssets) {
        if ($assetNames -notcontains $requiredAsset) {
            return $false
        }
    }

    return $true
}

$arquivosVelopackObrigatorios = @(
    'releases.win.json',
    "Coopertral.RNTRCDigital-$Versao-full.nupkg",
    'Coopertral.RNTRCDigital-win-Setup.exe'
)
$arquivosInstaladorObrigatorios = @(
    'Instalar-Coopertral-RNTRC.exe',
    'Instalar-Coopertral-RNTRC.exe.sha256'
)

$releaseExistente = Get-ReleaseMetadata
$uploadConcluido = Test-ReleaseHasAssets $releaseExistente $arquivosVelopackObrigatorios
if ($uploadConcluido) {
    Write-Host "A versão v$Versao já está publicada com todos os arquivos de atualização. Nenhum pacote será reenviado." -ForegroundColor Green
}
elseif ($null -ne $releaseExistente -and $releaseExistente.isDraft) {
    Write-Warning "Foi encontrado um rascunho incompleto da versão v$Versao. Ele será removido antes da nova tentativa."
    & $ghExecutable release delete "v$Versao" --repo $repositorioGitHubNome --cleanup-tag --yes
    if ($LASTEXITCODE -ne 0) {
        throw "Não foi possível remover o rascunho incompleto v$Versao do GitHub."
    }
}
elseif ($null -ne $releaseExistente) {
    Remove-Variable githubToken -ErrorAction SilentlyContinue
    throw "A versão v$Versao já foi publicada, mas está incompleta. Não é seguro substituí-la automaticamente; publique uma versão mais nova."
}

$totalTentativasUpload = 4
for ($tentativa = 1; $tentativa -le $totalTentativasUpload -and -not $uploadConcluido; $tentativa++) {
    Write-Host ''
    Write-Host "Enviando pacotes ao GitHub — tentativa $tentativa de $totalTentativasUpload..." -ForegroundColor Cyan

    dotnet vpk upload github `
        --outputDir $pastaReleases `
        --repoUrl $repositorioGitHub `
        --token $githubToken `
        --timeout 60 `
        --merge true `
        --publish true `
        --releaseName "Coopertral RNTRC $Versao" `
        --tag "v$Versao" `
        --targetCommitish main

    if ($LASTEXITCODE -eq 0) {
        $uploadConcluido = $true
        break
    }

    $releaseInterrompida = Get-ReleaseMetadata
    if (Test-ReleaseHasAssets $releaseInterrompida $arquivosVelopackObrigatorios) {
        Write-Warning "O Velopack retornou erro, mas o GitHub confirmou que a versão v$Versao foi publicada por completo."
        $uploadConcluido = $true
        break
    }

    if ($null -ne $releaseInterrompida -and $releaseInterrompida.isDraft) {
        Write-Warning "A tentativa deixou um rascunho incompleto. Limpando o rascunho para evitar conflito com releases.win.json."
        & $ghExecutable release delete "v$Versao" --repo $repositorioGitHubNome --cleanup-tag --yes
        if ($LASTEXITCODE -ne 0) {
            Remove-Variable githubToken -ErrorAction SilentlyContinue
            throw "O envio falhou e o rascunho incompleto v$Versao não pôde ser removido."
        }
    }

    if ($tentativa -lt $totalTentativasUpload) {
        $espera = 10 * $tentativa
        Write-Warning "O GitHub interrompeu o envio. Nova tentativa automática em $espera segundos."
        Start-Sleep -Seconds $espera
    }
}

if (-not $uploadConcluido) {
    Remove-Variable githubToken -ErrorAction SilentlyContinue
    throw "Falha ao publicar os pacotes após $totalTentativasUpload tentativas. Os arquivos locais foram preservados e o mesmo comando poderá retomar o envio."
}

$releasePublicada = Get-ReleaseMetadata
$instaladorEnviado = Test-ReleaseHasAssets $releasePublicada $arquivosInstaladorObrigatorios
if ($instaladorEnviado) {
    Write-Host "O instalador final e seu checksum já estão publicados. Nenhum arquivo será reenviado." -ForegroundColor Green
}
for ($tentativa = 1; $tentativa -le $totalTentativasUpload; $tentativa++) {
    if ($instaladorEnviado) {
        break
    }

    & $ghExecutable release upload "v$Versao" $instaladorFinal $checksumInstalador --repo $repositorioGitHubNome --clobber
    if ($LASTEXITCODE -eq 0) {
        $instaladorEnviado = $true
        break
    }

    if ($tentativa -lt $totalTentativasUpload) {
        $espera = 10 * $tentativa
        Write-Warning "O envio do instalador foi interrompido. Nova tentativa automática em $espera segundos."
        Start-Sleep -Seconds $espera
    }
}

if (-not $instaladorEnviado) {
    Remove-Variable githubToken -ErrorAction SilentlyContinue
    throw "A atualização foi publicada, mas o instalador não foi anexado após $totalTentativasUpload tentativas. Execute novamente o mesmo comando para retomar."
}
Remove-Variable githubToken -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "Versão $Versao criada com sucesso." -ForegroundColor Green
Write-Host "Release publicado em $repositorioGitHub/releases/tag/v$Versao"
Write-Host 'Para uma primeira instalação, baixe e distribua Instalar-Coopertral-RNTRC.exe.'
Write-Host 'As instalações existentes encontrarão esta versão automaticamente na próxima abertura.'

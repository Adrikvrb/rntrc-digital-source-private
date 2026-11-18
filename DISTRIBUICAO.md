# Distribuição e atualização automática

O aplicativo usa Velopack para instalação e atualização. Cada computador deve executar `Instalar-Coopertral-RNTRC.exe` somente na primeira instalação. Esse instalador verifica se o OneDrive está presente e contém uma cópia oficial assinada do instalador da Microsoft, além do Setup do aplicativo. Depois disso, uma tela de carregamento verifica a origem central em toda abertura. Quando encontra uma versão mais nova, ela é baixada, instalada e o aplicativo é reaberto automaticamente, sem depender de um botão na tela principal.

## Origem central configurada

As atualizações são publicadas no repositório público abaixo, que contém somente binários e pacotes de distribuição — nunca o código-fonte, históricos ou credenciais:

```text
https://github.com/Adrikvrb/coopertral-rntrc-releases
```

O aplicativo lê diretamente o catálogo e os pacotes públicos do último Release, sem usar a API anônima do GitHub e sem guardar token. Somente o computador do administrador precisa do GitHub CLI autenticado para publicar uma versão.

## Publicar a primeira versão

Instale o GitHub CLI e faça a autenticação uma única vez:

```powershell
gh auth login
```

Depois, no PowerShell e dentro da pasta deste projeto:

```powershell
.\Publicar-Atualizacao.ps1 -Versao 1.0.20
```

O script cria os pacotes, publica o GitHub Release e inclui `Instalar-Coopertral-RNTRC.exe`. Baixe ou distribua esse arquivo para a primeira instalação. O arquivo `Coopertral.RNTRCDigital-win-Setup.exe` também publicado é o instalador interno do Velopack e não possui a verificação adicional do OneDrive.

## Publicar uma alteração futura

Depois de ajustar o código — por exemplo, se a ANTT mudar um campo — aumente a versão e execute novamente:

```powershell
.\Publicar-Atualizacao.ps1 -Versao 1.0.21 -SomenteAtualizacao
```

O modo `-SomenteAtualizacao` não baixa nem incorpora novamente o OneDrive e não recria o instalador completo. Não é necessário copiar arquivos manualmente. Na próxima abertura, as instalações existentes encontrarão a versão publicada, farão a atualização e reabrirão o aplicativo automaticamente. Omita essa opção apenas quando quiser gerar também um novo instalador para computadores novos.

## Assinatura e controle

Antes da distribuição geral, assine o instalador e os executáveis com um certificado de assinatura de código da Coopertral. Mantenha acesso de escrita à pasta de atualizações somente para os responsáveis pela publicação e faça uma cópia da versão anterior antes de liberar uma nova.

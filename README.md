# Coopertral - RNTRC Digital

Aplicativo Windows para conduzir o fluxo de inclusão ou exclusão de veículos no RNTRC, obtenção do extrato atualizado e encaminhamento ao setor de cadastro.

## Estado atual

Esta entrega é um **piloto automatizado conectado ao portal oficial**. Ela permite montar um único pedido com várias inclusões e exclusões, valida cada par de placa e RENAVAM, bloqueia itens duplicados e abre o RNTRC Digital dentro de uma janela segura do próprio aplicativo. O funcionário faz o login pessoal no gov.br; depois do retorno ao RNTRC, o restante do lote começa automaticamente.

Na janela do portal, o aplicativo:

- seleciona a Coopertral no perfil do transportador, abre Transportador › Gerenciamento de Frota, seleciona novamente o CNPJ `86.442.720/0001-22` na tela intermediária e clica em Criar Pedido;
- mantém o lote e o andamento visíveis enquanto a automação trabalha no RNTRC;
- preenche placa e RENAVAM e aciona a verificação oficial nas inclusões;
- envia cada inclusão diretamente ao formulário da ANTT e registra como erro quando o portal informa que o veículo já está cadastrado ou rejeita os dados;
- procura placa e RENAVAM na frota paginada e confirma as exclusões no pedido;
- salva cada item sequencialmente e pausa com uma mensagem clara se a ANTT exigir algum campo que não possa ser determinado automaticamente;
- apresenta uma confirmação conjunta antes de finalizar o pedido;
- reconhece a nova tela de Emitir Extrato, baixa o PDF autenticado para a pasta Downloads e abre o rascunho no Outlook com o arquivo anexado.

Falhas aparecem imediatamente no quadro de andamento e também entram no histórico com placa, RENAVAM, tipo de operação, horário, computador e mensagem. O histórico é persistente: cada máquina mantém uma cópia local e, quando encontra no OneDrive uma pasta chamada `Coopertral - Histórico RNTRC`, grava e lê o histórico compartilhado automaticamente. Os registros são divididos em arquivos CSV mensais por computador para evitar conflitos de gravação. Usuário e senha do gov.br nunca são copiados para o formulário do aplicativo.

## Histórico compartilhado no OneDrive

O formato utilizado é CSV UTF-8, com uma linha por ocorrência. É mais compacto que criar um arquivo JSON para cada operação e continua legível no Excel. Cada computador escreve somente no seu próprio arquivo mensal, enquanto o aplicativo reúne os arquivos e mostra as 500 ocorrências mais recentes.

Os arquivos operacionais possuem proteção automática. Antes de substituir uma fotografia atual da frota ou dos cooperados, o aplicativo guarda a versão anterior em uma subpasta `Backups`; históricos acrescentados continuamente recebem uma cópia diária. São mantidas as 20 versões mais recentes de cada arquivo e, se o arquivo ativo estiver ilegível, a leitura tenta a cópia válida mais recente. Arquivos de eventos com 5.000 registros continuam em `parte-002`, `parte-003` e assim por diante, sem apagar as partes anteriores. O administrador pode acompanhar o espaço ocupado por essas cópias na tela **Banco de dados**.

Quando uma cópia de segurança precisa ser usada, o aplicativo registra um incidente local e compartilhado, alerta a sessão administradora e mostra um contador no menu **Banco de dados**. O detalhe informa o arquivo afetado, o backup utilizado, o intervalo que deve ser conferido e, em arquivos por linhas, quantas linhas ficaram ilegíveis. Em fotografias JSON totalmente corrompidas não é possível garantir uma quantidade exata; nesse caso, a tela informa quantos registros existiam na última cópia válida. A confirmação de análise do administrador também fica registrada, sem apagar o incidente.

Para ativar o compartilhamento:

1. crie no OneDrive do responsável a pasta `Coopertral - Histórico RNTRC`;
2. compartilhe a pasta com a conta Microsoft utilizada em cada computador;
3. em cada conta, use **Adicionar atalho aos Meus arquivos** e deixe o OneDrive sincronizar a pasta;
4. abra novamente o aplicativo. A tela de histórico mostrará `OneDrive conectado`.

Na primeira abertura em que a pasta ainda não estiver sincronizada, o aplicativo mostra o assistente **Vincular banco de dados**. O botão abre diretamente a pasta oficial compartilhada da Coopertral e acompanha o OneDrive a cada dois segundos. Depois que o usuário escolhe **Adicionar atalho aos Meus arquivos**, o assistente reconhece a pasta e fecha automaticamente. Se o OneDrive não estiver instalado, o mesmo botão abre a página oficial de instalação da Microsoft.

Se a pasta não estiver disponível, o aplicativo continua salvando em `%LOCALAPPDATA%\Coopertral\RNTRCDigital\HistoricoLocal`. Quando a pasta compartilhada for encontrada numa abertura posterior, os registros locais pendentes serão enviados para ela sem duplicação.

O perfil do navegador é armazenado em `%LOCALAPPDATA%\Coopertral\RNTRCDigital\PortalSession` para conservar a sessão web. Usuário, senha e confirmações são digitados somente nas páginas oficiais do gov.br e não são expostos na interface do aplicativo.

Os destinatários do extrato aparecem na tela principal e também na confirmação de abertura do pedido. O arquivo `email-destino.txt` configura `cadastro@coopertral.com.br`, `adrik@coopertral.com.br`, `contabilidade@coopertral.com.br` e `afonso@coopertral.com.br`. Quando o PDF do extrato é baixado após a finalização, o aplicativo tenta enviá-lo automaticamente pelo Outlook. Na sessão administradora, o Gmail automático configurado neste computador é usado como alternativa.

O anexo automático usa a integração do Outlook clássico para Windows. Caso a máquina utilize apenas o Novo Outlook ou outro aplicativo de e-mail, o rascunho ainda é preenchido pelo aplicativo padrão, a pasta do extrato é aberta e o corpo recebe um aviso para que o PDF seja anexado manualmente antes do envio.

## Atualizações

O projeto possui instalador e atualização automática baseados em Velopack. As instalações feitas pelo Setup abrem primeiro uma tela de carregamento, leem diretamente os arquivos públicos do último Release de `Adrikvrb/coopertral-rntrc-releases`, baixam uma versão mais nova quando necessário e aplicam a atualização com reinicialização automática. A consulta não usa a API anônima limitada do GitHub. O repositório recebe somente os binários compilados; código-fonte, históricos e credenciais não são publicados. Não existe um botão manual de atualização na tela principal.

Consulte [DISTRIBUICAO.md](DISTRIBUICAO.md) para definir a origem, gerar o primeiro instalador e publicar versões futuras.

## Arquitetura para a implantação definitiva

1. **Aplicativo do funcionário:** recebe todas as inclusões e exclusões do pedido, pede uma confirmação conjunta e mostra o andamento. O login ocorre diretamente no gov.br.
2. **API de orquestração da Coopertral:** autentica o funcionário, aplica perfis de acesso, cria a solicitação e mantém a trilha de auditoria.
3. **Executor controlado:** realiza a interação autorizada com o RNTRC Digital em uma máquina ou ambiente administrado pela cooperativa, com autenticação forte e registro de uso.
4. **Serviço de documentos:** confere que o extrato foi realmente emitido depois da alteração, calcula o hash do arquivo e o armazena com o protocolo.
5. **Serviço de e-mail:** envia o extrato para um destinatário pré-configurado e só conclui o processo após receber confirmação de entrega do provedor.

Para reduzir risco e melhorar a responsabilização, deve-se avaliar com a governança da cooperativa o uso de contas gov.br individuais e do selo de colaborador da pessoa jurídica, previsto pela ANTT, em vez de compartilhar a identidade da cooperativa entre funcionários.

## Pendências para fechar o processo ponta a ponta

- homologar com a ANTT e com a governança da Coopertral o uso da automação do portal;
- homologar o rascunho com anexo nas versões do Outlook existentes nas máquinas;
- definir o responsável legal por cada operação e o fluxo de aprovação das exclusões;
- homologar o uso da conta gov.br e a forma de autorização dos funcionários;
- definir retenção do extrato e dos logs conforme LGPD e política interna;
- homologar inclusão, exclusão, falha, sessão expirada, indisponibilidade do gov.br e divergência de RENAVAM;
- manter intervenção humana para CAPTCHA, MFA ou confirmação exigida pelo gov.br, sem tentar contornar esses controles.

## Executar

Abra `RNTRCDigital.slnx` no Visual Studio ou execute:

```powershell
dotnet run --project .\RNTRCDigital\RNTRCDigital.csproj
```

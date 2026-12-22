# BTHaven só controla o áudio, nunca a conexão Bluetooth
**Autor:** Evandro · **Data:** 2026-10-21 · **Porte:** médio · **Status:** em execução — falta só o CP2 (aceite manual)

## 1. Objetivo
O BTHaven passa a ligar/desligar o áudio de um celular que **o Windows já conectou**, sem iniciar, segurar nem atrapalhar a conexão Bluetooth do PC. Quando a chave de áudio é ligada, o som deve começar rápido e sem reabrir a conexão.
Por quê: com o app aberto o celular não consegue conectar no Windows, e o áudio leva 30–40 s ou nem começa.

## 2. Escopo
- Dentro: remover toda atividade Bluetooth que o app inicia sozinho; abrir o áudio só quando o usuário liga a chave; medir o tempo até o primeiro som.
- Fora: parear/conectar/desconectar pelo app (não existe hoje e não será criado); HFP/chamadas; visual; instalar o app na máquina.

## 3. Critérios de aceite
- CA1 (sem escuta): Dado o app aberto e nenhuma chave ligada, quando o celular conecta ou desconecta, então o app não cria nenhuma `AudioPlaybackConnection`. → `dotnet test tests/BTHaven.Core.Tests` (padrão da escuta = desligado) + log da sessão sem `A2DP.Listener.Started` nem `A2DP.Connection.Requested`.
- CA2 (sem sondagem): Dado um celular presente mas não conectado, então o app não faz consulta GATT, RFCOMM nem Open nele. → teste novo em `BatteryTelemetryCoordinatorTests` + log sem `Battery.Gatt.QueryStarted` para ele.
- CA3 (conexão livre): Com o app aberto, conectar o celular pelo menu do Windows e pelo menu do celular funciona como com o app fechado, 5 de 5 vezes. → roteiro manual do Evandro (CP2).
- CA4 (áudio rápido): Dado o celular conectado no Windows, quando a chave é ligada, então ocorre 1 Start + 1 Open, nenhum Refresh, e `OpenResult.elapsedMs` ≤ 3000 em 5 de 5. Meta de som: ≤ 5 s após o play no celular. → testes de `A2dpSinkService` + log + cronômetro no CP2.
- CA5 (medir): O log registra `A2DP.Audio.FirstSignal` com `msSinceOpened` na primeira amostra de pico > 0 no endpoint padrão. → teste da lógica de decisão + presença do evento no CP2.

## 4. Contexto verificado
- Logs reais (08–20/10): `OpenAsync` = `Success` em 60 de 60 tentativas, 0,1–13 s. O problema não é falha de abertura.
- `src/BTHaven.App/MainPage.xaml.cs:550-565` e `AppSettingsPolicy.cs:34`: a escuta A2DP em **todo** celular emparelhado vem **ligada por padrão** (`DefaultAllowIncomingConnections = true`).
- `A2dpSinkService.cs:19,280,569`: 3 s depois de cada `Opened` o app descarta e recria a conexão (refresh). `A2dpSinkService.cs:812-815`: `refreshDelay == null` desliga o refresh.
- `A2dpAutoReconnectService.cs:RunAsync`: com reconexão armada, repete `ConnectAsync` com backoff mesmo com o celular desconectado; espera até 30 s por mudança de estado (`stateChangeTimeout`, linha 49).
- `BatteryTelemetryCoordinator.cs:75-81`: consulta todo dispositivo `IsPresent`, conectado ou não. `GattBatteryProvider.cs:124,136-138`: `BluetoothLEDevice.FromIdAsync` + GATT `Uncached`, o que obriga o Windows a abrir conexão LE com o celular. Foram 198 consultas GATT nos logs; o S26 Ultra responde `Unreachable`.
- `MainPage.Actions.cs:33`: o inspetor (RFCOMM/GATT `Uncached`) só roda por ação do usuário. Não muda.
- Não existe `PairAsync`/`Unpair`/`Disconnect` no código. Padrão de teste: `tests/BTHaven.IntegrationTests/A2dpSinkServiceTests.cs`.

## 5. Desenho
- Causa dos 30–40 s **não provada**. Hipóteses em ordem: (H1) refresh derruba o stream recém-aberto e dobra a espera; (H2) o celular não inicia o stream até o play/roteamento; (H3) reconexão em laço. T3 e T4 removem H1 e H3; T5 mede H2. Não afirmo causa antes da medição.
- Escuta: padrão desligado. Chave ligada = a conexão atual (ela mesma escuta o alvo). Chave desligada = libera. Troco a chave de armazenamento (`AllowIncomingA2dpConnections` → `...V2`) para o novo padrão valer também para quem já tem o valor antigo salvo.
- Refresh: `A2dpSinkService` público passa `refreshDelay: null`. O código fica parado e testado pelo construtor interno. `shortcut: código de refresh sem uso, apagar depois da medição do T5`.
- Reconexão: deixa de insistir. Só tenta abrir quando o Windows reporta o dispositivo **conectado** (predicado injetado `Func<string,bool> isTargetConnected`, alimentado por `BluetoothDeviceModel.IsConnected` via mapa alvo→dispositivo do `MediaConnectionCoordinator`). Reage ao evento de conexão em vez de contar tempo.
- Bateria: só dispositivos `IsPresent && IsConnected`. Desconectado mostra "desconectado" sem consulta.
- T5: leitura de pico do endpoint de renderização padrão por `IAudioMeterInformation` (interop COM mínimo, sem dependência nova), amostra a cada 250 ms por até 60 s após `Opened`; só log, sem afirmar audibilidade na UI.
- Mapa de arquivos: modificar `AppSettingsPolicy.cs`, `AppSettings.cs`, `A2dpSinkService.cs`, `A2dpAutoReconnectService.cs`, `MediaConnectionCoordinator.cs`, `BatteryTelemetryCoordinator.cs`, `docs/limitations.md`, `docs/architecture.md`; criar `src/BTHaven.Windows/Audio/AudioSignalProbe.cs`.

## 6. Restrições, riscos, suposições
- Risco: sem refresh, a primeira abertura "fria" pode ficar muda (docs/limitations.md:13). Mitigação: o ciclo desligar/ligar da chave continua valendo; o T5 mostra se é preciso voltar o refresh (reverter = voltar `DefaultRefreshDelay` no construtor).
- Risco: com a escuta desligada, o celular não abre áudio pelo menu dele; só depois de ligar a chave no BTHaven. É o comportamento pedido.
- Risco: a árvore tem 3.397 linhas não commitadas; sem commit não há ponto de volta.
- S1: as mudanças se aplicam à árvore atual, sem commit (não commito sem pedido).
- S2: não instalo nem substituo o app em uso; entrego o build e o roteiro de teste.
- Perguntas abertas: P1–P3 (resumidas na conversa).

## 7. Microtasks

### T1 · Bateria só consulta dispositivo conectado · sonnet [P]
- Serve: CA2
- Depende de: nenhuma
- Arquivos: modificar `src/BTHaven.Core/Battery/BatteryTelemetryCoordinator.cs:75-81`; testes em `tests/BTHaven.Core.Tests/BatteryTelemetryCoordinatorTests.cs`; NÃO mexer: `GattBatteryProvider.cs`, `WindowsDevicePropertiesBatteryProvider.cs`
- Fazer: trocar `.Where(device => device.IsPresent)` por `IsPresent && IsConnected`. Dispositivo fora do filtro não entra em `work` e não chama nenhum provider. Teste novo: lista com 1 conectado e 1 presente-desconectado, o provider fake recebe só 1 chamada.
- Pronto quando: teste novo falha antes e passa depois; testes existentes do arquivo passam.
- Verificar: `dotnet test tests/BTHaven.Core.Tests/BTHaven.Core.Tests.csproj -c Release --filter BatteryTelemetryCoordinator` → todos verdes.
- [x] feito

### T2 · Escuta desligada por padrão · sonnet [P]
- Serve: CA1
- Depende de: nenhuma
- Arquivos: modificar `src/BTHaven.Core/Settings/AppSettingsPolicy.cs:34` e `:100`, `src/BTHaven.App/AppSettings.cs:19`; testes em `tests/BTHaven.Core.Tests` (arquivo de `AppSettingsPolicy`); NÃO mexer: `A2dpSinkService.cs`
- Fazer: `DefaultAllowIncomingConnections = false`; chave `AllowIncomingA2dpConnectionsV2`; ajustar o texto do setting em `MainPage.Settings.cs` (achar com grep `AllowIncoming`) para "Aceitar áudio iniciado pelo celular (avançado)". Teste: valor ausente → `false`; `"True"` → `true`.
- Pronto quando: `ParseAllowIncomingConnections(null)` é `false`; nenhum teste existente quebra; texto do setting atualizado.
- Verificar: `dotnet test tests/BTHaven.Core.Tests/BTHaven.Core.Tests.csproj -c Release` → verde.
- [x] feito

### T3 · Desligar o refresh automático · direto [P]
- Serve: CA4
- Depende de: nenhuma
- Arquivos: modificar `src/BTHaven.Windows/Audio/A2dpSinkService.cs:62` (trocar `DefaultRefreshDelay` por `null`); NÃO mexer: construtor interno e os testes de refresh
- Fazer: construtor público passa `refreshDelay: null`. Teste novo: `new A2dpSinkService(logger)` + fake via construtor interno sem delay → após `Opened`, nenhum `A2DP.Connection.Refreshing`.
- Pronto quando: teste novo verde; `A2dpSinkServiceTests` existentes verdes.
- Verificar: `dotnet test tests/BTHaven.IntegrationTests/BTHaven.IntegrationTests.csproj -c Release --filter A2dpSinkService` → verde.
- [x] feito

### CP1 · após T1–T3 · direto
- Verificar: `dotnet build BTHaven.slnx -c Release -p:Platform=x64`, `dotnet test` dos dois projetos de teste, revisão do diff acumulado.

### T4 · Reconexão só reage ao Windows conectado · opus
- Serve: CA1, CA3
- Depende de: CP1
- Arquivos: modificar `A2dpAutoReconnectService.cs` (`RunAsync`), `MediaConnectionCoordinator.cs`, `MainPage.xaml.cs` (ligação do predicado); testes em `A2dpAutoReconnectServiceTests.cs`
- Fazer: injetar `Func<string,bool> isTargetConnected`. No laço: alvo existente mas dispositivo desconectado → não chama `ConnectAsync`, espera o próximo evento de conexão (sem backoff cego). Reduzir `stateChangeTimeout` de 30 s para o necessário só se o teste mostrar que o laço depende dele.
- Pronto quando: teste "desconectado → zero `ConnectAsync`" e "conectou → 1 `ConnectAsync`" verdes; testes existentes do arquivo ajustados sem perder cobertura.
- Verificar: `dotnet test tests/BTHaven.IntegrationTests/BTHaven.IntegrationTests.csproj -c Release --filter A2dpAutoReconnect` → verde.
- [x] feito

### T5 · Medir o tempo até o primeiro som · opus
- Serve: CA5
- Depende de: CP1
- Arquivos: criar `src/BTHaven.Windows/Audio/AudioSignalProbe.cs`; modificar `A2dpSinkService.cs` (disparar após `Opened`); teste da lógica de decisão (pico > limiar, janela, cancelamento)
- Fazer: sonda amostra o pico do endpoint padrão a cada 250 ms por até 60 s após `Opened`; loga `A2DP.Audio.FirstSignal {msSinceOpened}` ou `A2DP.Audio.NoSignal {windowMs}`. Cancela ao fechar a conexão. Falha da sonda nunca afeta o áudio.
- Pronto quando: lógica testada com fonte de pico falsa; falha do COM só gera log de aviso; nada de afirmação de audibilidade na UI.
- Verificar: `dotnet test ... --filter AudioSignalProbe` → verde; evento aparece no CP2.
- [x] feito

### T6 · Atualizar docs · sonnet
- Serve: CA1, CA4
- Depende de: T2–T5
- Arquivos: modificar `docs/limitations.md:11-13`, `docs/architecture.md` (parágrafo do `A2dpSinkService`), `README.md` (trechos de "phone-initiated")
- Fazer: descrever o novo contrato "BTHaven nunca inicia conexão Bluetooth; só abre áudio de dispositivo já conectado". Sem inventar resultado de teste.
- Pronto quando: nenhum trecho ainda diz que a escuta é padrão ou que o refresh é automático.
- Verificar: `grep -n "phone-initiated\|refresh" docs README.md` → só ocorrências coerentes.
- [x] feito

### CP2 · aceite manual · Evandro + direto
- Verificar: build instalável entregue; roteiro: (1) app aberto, conectar o celular pelo Windows ×5; (2) idem pelo celular ×5; (3) ligar a chave ×5 com cronômetro; (4) enviar o log para eu ler `OpenResult.elapsedMs` e `FirstSignal`.

## 8. Registro
2026-10-21 — spec criada a partir dos logs de 08–20/10 e da leitura do código; causa dos 30–40 s deliberadamente não afirmada.
2026-10-22 — aprovada ("prossiga"). P1 escuta desligada por padrão: sim. P2 remover refresh automático: sim. P3 reconexão só com Windows conectado: sim. Sem commit de checkpoint (não autorizado).
2026-10-22 — T3 sem teste novo: o construtor público usa a fábrica WinRT real; o caminho `refreshDelay: null` já é o padrão do construtor interno usado pelos testes existentes.
2026-10-22 — T4 ampliado (mesmo objetivo/CA, sem mudar escopo): (a) `BluetoothMediaEligibility` passou a exigir `IsConnected`; a chave e o botão "Conectar" do hub/bateria faziam o PC chamar um celular desconectado. (b) Reconexão por borda do link do Windows: abre só na transição desconectado→conectado, após 3 s de folga para o celular abrir sozinho; áudio fechado com o link de pé não é reaberto. (c) Linha mantém a chave usável com áudio ativo, para sempre poder desligar. 9 testes antigos que codificavam "conectar aparelho desconectado" foram reescritos; 3 testes novos com mutação confirmada.
2026-10-22 — CP1: build da solução OK; Core 179/179; Integration 244/244 (a falha de hardware da linha de base passou nesta execução).
2026-10-22 — T5: a sonda com `[ComImport]` falhava (InvalidCastException 0x80004002, passo `enumerator`) sempre que WinRT abria A2DP no mesmo processo — no app isso seria sempre. Trocada por `CoCreateInstance` + chamadas diretas na vtable, numa thread MTA dedicada e síncrona, com reabertura a cada tick e liberação do COM. Explicação consistente com o `ComWrappers` global do CsWinRT (não inspecionado diretamente).
2026-10-22 — Achado: `WindowsAudioServicesSmokeTests.A2dp_service_opens_the_first_windows_remote_audio_target` abre A2DP real com o celular emparelhado a cada `dotnet test`. Rodar a suíte com `--filter "RequiresHardware!=BluetoothAudio"` para não tocar no celular.
2026-10-22 — Pacote `dist/BTHaven-1.0.0.4-x64.msix` (manifesto 1.0.0.4, assinatura Valid 431E…C618). Não instalado.

## 9. Resultado por CA (2026-10-22)
- CA1 → automatizado OK (`Incoming_connections_are_off_by_default`); log da sessão 1.0.0.4 instalada (22/10 01:05): `Listening.Applied enabled=false`, 0 `Listener.Started`, 0 `Connection.Requested`.
- CA2 → automatizado OK (`Refresh_does_not_query_present_devices_that_are_not_connected`); log da mesma sessão: S26 presente e desconectado, 0 `Battery.Gatt.QueryStarted`.
- CA3 → pendente (manual, CP2).
- CA4 → refresh fora do construtor público; reconexão por borda coberta por 2 testes com mutação; tempos (`OpenResult.elapsedMs` ≤ 3000, som ≤ 5 s) pendentes no CP2.
- CA5 → 7 testes da sonda OK, inclusive o medidor COM real com A2DP abrindo em paralelo; evento no log de campo pendente no CP2.
- Suítes: Core 179/179; Integration 249/249 (sem o teste de A2DP real).
2026-10-22 — 1.0.0.3 removido e 1.0.0.4 instalado a pedido do usuário; backup de Settings/LocalState do 1.0.0.3 no scratchpad da sessão.
2026-10-22 — ERRO DE DESENHO no T2, corrigido: com a escuta desligada o celular conectava e caía em 3–4 s (4 vezes no log de 01:36–01:37), porque o Windows não oferece perfil de mídia sem uma `AudioPlaybackConnection` iniciada. A escuta é passiva (só torna o PC receptor; quem conecta é o celular), então não violava o pedido. Padrão voltou a ligado (chave V2 mantida), rótulo sem "(avançado)", docs corrigidos. Core 179/179; Integration 248/249 (só o teste de hardware do inspetor, que exige celular conectado — igual à linha de base). Não empacotado nem instalado.
2026-10-22 — Aberto: com a escuta ligada, desligar a chave fecha o áudio, mas a escuta recriada pode deixar o celular reabrir sozinho. Proposta: chave por aparelho = "escutar este aparelho" (desligada tira o aparelho da escuta; ligada escuta e só abre se o Windows já conectou). Aguarda ok do usuário.

2026-12-22 - Causa raiz do "conecta mas não sai som": a escuta (`AudioPlaybackConnection` iniciada) era criada, mas ninguém abria o áudio. O Windows conectar o celular não abre o A2DP; o PC precisa chamar `OpenAsync`. Sem isso o som só vinha quando o usuário desligava e ligava a chave. Dois agravantes: a escuta só subia depois do inventário inteiro, e cada mudança de conexão rearmava a reconexão do zero.

2026-12-22 - Novo comportamento (substitui "abrir o áudio só quando o usuário liga a chave", da seção 2): o celular conecta e o PC abre o áudio sozinho, com a opção "Aceitar áudio iniciado pelo celular" ligada (padrão).
- Tentativas em 0, 2, 5 e 10 s, uma rodada por conexão. Áudio fechado pelo usuário ou pelo celular fica fechado até o celular reconectar. Outro aparelho tocando nunca é interrompido.
- O BTHaven continua sem parear, conectar ou desconectar o Bluetooth.
- A escuta sobe antes do inventário (`AudioReceiverHost`) e acompanha os alvos novos (`A2dpTargetWatcher`). Rearmar a reconexão para o mesmo alvo não faz nada.
- Na tela, a reconsulta de recursos espera 1,5 s após a última mudança; quando só a conexão mudou, HFP e volume remoto não são refeitos.
- "Sair" espera no máximo 5 s.

2026-12-22 - Verificação: só automatizada (`LinkAutoOpenTests` e as duas suítes sem hardware). O CP2 continua aberto: falta medir `OpenResult.elapsedMs` e `FirstSignal` com o celular real.

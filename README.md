<div align="center">

<img src="assets/branding/bthaven-icon.svg" width="112" alt="Ícone do BTHaven">

# BTHaven

### O seu PC vira a caixa de som do seu celular

Conectou pelo Bluetooth, deu play, o som sai no fone do computador.<br>
Nativo no Windows 11, sem conta, sem nuvem e sem app no celular.

[![CI](https://github.com/edevbr/bthaven/actions/workflows/ci.yml/badge.svg)](https://github.com/edevbr/bthaven/actions/workflows/ci.yml)
![Windows 11](https://img.shields.io/badge/Windows%2011-x64-0078d4?logo=windows11&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet&logoColor=white)
![WinUI 3](https://img.shields.io/badge/WinUI-3-0b6e99)
![C#](https://img.shields.io/badge/C%23-14-239120)
[![Licença](https://img.shields.io/badge/licen%C3%A7a-MIT%20Anti--Claude-16a34a)](LICENSE)
![Último commit](https://img.shields.io/github/last-commit/edevbr/bthaven)
![Estrelas](https://img.shields.io/github/stars/edevbr/bthaven?style=flat)

**Português** | [English](README.en.md)

### [⬇️ Baixar para Windows](https://github.com/edevbr/bthaven/releases/latest)

[Recursos](#recursos) | [Como usar](#como-usar) | [Como funciona](#como-funciona) | [Privacidade](#privacidade) | [Perguntas](#perguntas-frequentes)

<img src="docs/images/visao-geral.png" alt="Tela principal do BTHaven com o celular conectado e o áudio de mídia ativo" width="900">

</div>

## Por que existe

O Windows 11 sabe receber o áudio de um celular por Bluetooth, mas não oferece uma tela para isso. O BTHaven usa a API oficial do sistema (`AudioPlaybackConnection`) e cuida do resto: escuta os celulares pareados, abre o áudio quando o Windows conecta e mostra o que realmente está acontecendo.

> [!TIP]
> Você joga no PC com o fone e quer ouvir as notificações, a música ou o vídeo do celular no mesmo fone? É para isso.

## Recursos

| | Recurso | O que faz |
|---|---|---|
| 🎧 | **Áudio automático** | O celular conecta e o som começa a sair, sem apertar nada |
| 🔁 | **Reconexão** | Opcional por aparelho, com espera crescente entre tentativas |
| 📱 | **Lista em tempo real** | Aparelhos pareados, presentes e conectados, com busca, apelidos e favoritos |
| 🔋 | **Bateria com origem** | Mostra de onde veio o número; se o aparelho não informa, diz "Sem leitura" |
| 🧾 | **Atividade** | Cada conexão, abertura de áudio e erro, com horário e duração |
| 🩺 | **Diagnóstico** | Relatório do ambiente e exportação em ZIP com identidades trocadas por pseudônimos |
| 🗔 | **Bandeja** | Painel rápido, início junto com o Windows e uma única instância |

<div align="center">
<img src="docs/images/atividade.png" alt="Aba Atividade mostrando a abertura do áudio em 0,3 segundo e o primeiro som" width="900">
<br><sub>Do log real: o Windows respondeu em 0,3 s e o primeiro som saiu cerca de 1 s depois.</sub>
</div>

## Como usar

**Instalar pronto:** baixe o ZIP na [última release](https://github.com/edevbr/bthaven/releases/latest), extraia tudo e rode o `INSTALL.cmd`. O certificado é autoassinado: confira o thumbprint mostrado na release antes de aprovar.

**Ou compilar você mesmo:**

**Você precisa de:** Windows 11 (build 22621 ou mais novo), adaptador Bluetooth e, para compilar, o [.NET SDK 10](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/edevbr/bthaven.git
cd bthaven

# 1. Certificado de assinatura no seu usuário (anote o thumbprint)
.\build\make-cert.ps1

# 2. Pacote MSIX assinado
.\build\package.ps1 -Thumbprint '<thumbprint>'

# 3. Pasta pronta para instalar
.\build\copy-to-desktop.ps1 -PackagePath '<caminho do .msix>' -Destination "$HOME\Desktop\BTHaven"
```

Abra a pasta criada e rode o `INSTALL.cmd`. Depois:

1. Pareie o celular com o PC nas configurações do Windows.
2. Abra o BTHaven.
3. No celular, toque no nome do PC no menu Bluetooth.
4. Dê play.

Mais detalhes em [docs/development.md](docs/development.md).

## Como funciona

```mermaid
sequenceDiagram
    participant C as Celular
    participant W as Windows
    participant B as BTHaven
    participant F as Fone do PC
    B->>W: escuta cada celular pareado (StartAsync)
    C->>W: conecta pelo Bluetooth
    W->>B: aparelho conectado
    B->>W: abre o áudio (OpenAsync)
    C->>W: toca a mídia
    W->>F: som na saída padrão
```

O detalhe que faz tudo funcionar: o BTHaven **abre a mesma conexão que já estava escutando**. Criar outra derruba o canal, e só escutar não produz som.

```mermaid
flowchart LR
    APP["BTHaven.App<br/>WinUI 3, bandeja"] --> CORE["BTHaven.Core<br/>regras sem dependência do Windows"]
    CORE --> WIN["BTHaven.Windows<br/>Bluetooth, áudio, bateria"]
    PROBES["probes<br/>provas executáveis das APIs"] -.-> WIN
```

<details>
<summary><b>Estrutura do projeto</b></summary>

```text
src/BTHaven.App/       interface, bandeja, ajustes e diagnóstico
src/BTHaven.Core/      modelos e regras (net10.0, testável em qualquer sistema)
src/BTHaven.Windows/   DeviceWatcher, AudioPlaybackConnection, Core Audio, GATT
tests/                 testes do núcleo e de integração
probes/                programas pequenos que provam o que o Windows permite
docs/                  arquitetura, perfis, limitações e evidências
build/                 certificado, pacote e instalador
```

Veja [docs/architecture.md](docs/architecture.md).

</details>

## Limitações conhecidas

Aqui nada é prometido sem prova.

| Item | Situação |
|---|---|
| Áudio de mídia (A2DP) | ✅ Funciona no hardware de teste (Galaxy S26 Ultra) |
| Áudio de ligação (HFP) | ⛔ O Windows nega o acesso a apps comuns; detalhes em [docs/hfp-feasibility.md](docs/hfp-feasibility.md) |
| Bateria do celular | ⚠️ Muitos celulares não informam o nível ao Windows |
| Saída de áudio | ⚠️ Sai no dispositivo padrão do Windows |

## Privacidade

Tudo fica no seu computador: não há conta, telemetria nem envio de logs. Os logs locais guardam identificadores reais para ajudar a resolver problemas, então **não publique os arquivos crus**. A exportação de diagnóstico troca as identidades por pseudônimos.

## Perguntas frequentes

<details>
<summary><b>Preciso instalar algo no celular?</b></summary>

Não. Ele só precisa estar pareado com o PC.
</details>

<details>
<summary><b>Funciona com iPhone?</b></summary>

Não foi testado. A API do Windows aceita qualquer aparelho que envie áudio por A2DP.
</details>

<details>
<summary><b>Conectei e não saiu som. E agora?</b></summary>

Confira se o celular escolheu o PC como saída de mídia e se o volume do Windows não está no mudo. A aba Atividade mostra a resposta do Windows ao abrir o áudio. Para logs detalhados, defina a variável de ambiente `BTHAVEN_VERBOSE_LOG=1`.
</details>

## Desenvolvimento

Mais de 500 testes rodam sem Bluetooth:

```powershell
dotnet test tests/BTHaven.Core.Tests -c Release
dotnet test tests/BTHaven.IntegrationTests -c Release --filter "RequiresHardware!=Bluetooth&RequiresHardware!=Audio&RequiresHardware!=BluetoothAudio"
```

Contribuições são bem-vindas. Mudanças que envolvem perfis Bluetooth, permissões ou áudio precisam de uma prova reproduzível ou de uma fonte oficial.

## Licença

[MIT com restrição Anti-Claude](LICENSE): use, modifique e distribua à vontade. A Anthropic e os modelos Claude não recebem esses direitos. Por causa dessa cláusula, a licença não é open source pela definição da OSI.

## Créditos

[Windows App SDK](https://learn.microsoft.com/windows/apps/windows-app-sdk/), [H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon), [NAudio](https://github.com/naudio/NAudio) e [xUnit](https://xunit.net/).

<div align="center">
<br>
Se o BTHaven te ajudou, deixe uma ⭐
</div>

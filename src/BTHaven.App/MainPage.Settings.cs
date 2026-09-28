using BTHaven.Core.Devices;
using BTHaven.Core.Diagnostics;
using BTHaven.Core.Settings;
using BTHaven.Windows.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BTHaven_App;

public sealed partial class MainPage
{
    private BluetoothDevicePreferenceBook devicePreferences = BluetoothDevicePreferenceBook.Empty;
    private string? searchQuery;

    private BluetoothDevicePreference PreferenceFor(string deviceId) => devicePreferences.For(deviceId);

    private void PersistDevicePreferences() => AppSettings.WriteDevicePreferences(devicePreferences);

    private void ApplyDevicePreference(DeviceRowViewModel row, BluetoothDevicePreference preference)
    {
        devicePreferences = devicePreferences.With(row.Id, preference);
        PersistDevicePreferences();
        // A ordenacao depende de fixado e do nome exibido, entao a lista e reconstruida; a
        // identidade continua sendo o Id real, nunca o apelido.
        RefreshRows();

        // A selecao nao muda ao editar um apelido, entao o painel de detalhes e os textos que
        // embutem o nome exibido sao re-renderizados aqui, sem repetir consultas.
        if (selectedDeviceId is not null
            && SameId(selectedDeviceId, row.Id)
            && devices.TryGetValue(row.Id, out var selectedDevice))
        {
            RenderSelection(selectedDevice);
            RenderA2dpTargetText(selectedDevice);
        }
    }

    private void TogglePinned(DeviceRowViewModel row)
    {
        var preference = PreferenceFor(row.Id);
        ApplyDevicePreference(row, preference with { IsPinned = !preference.IsPinned });
        logger.Info("App.DevicePreference.Pinned", new Dictionary<string, object?>
        {
            ["deviceId"] = row.Id,
            ["pinned"] = !preference.IsPinned,
        });
    }

    private void ToggleFavorite(DeviceRowViewModel row)
    {
        var preference = PreferenceFor(row.Id);
        ApplyDevicePreference(row, preference with { IsFavorite = !preference.IsFavorite });
        logger.Info("App.DevicePreference.Favorite", new Dictionary<string, object?>
        {
            ["deviceId"] = row.Id,
            ["favorite"] = !preference.IsFavorite,
        });
    }

    private async Task EditAliasAsync(DeviceRowViewModel row)
    {
        var aliasBox = new TextBox
        {
            Text = PreferenceFor(row.Id).Alias ?? string.Empty,
            PlaceholderText = "Apelido exibido apenas neste computador",
            MaxLength = 60,
            Header = "Apelido",
        };
        var dialog = new ContentDialog
        {
            Title = "Apelido do dispositivo",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    aliasBox,
                    new TextBlock
                    {
                        Text = "O apelido é apenas exibição local: a identidade e a correlação continuam usando o Id real do dispositivo, e ele não é gravado nos logs nem incluído nos diagnósticos.",
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Resources["CaptionText"],
                    },
                },
            },
            PrimaryButtonText = "Salvar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var alias = aliasBox.Text?.Trim();
        // O apelido nunca vai para o log: registra-se apenas que ele mudou.
        logger.Info("App.DevicePreference.AliasChanged", new Dictionary<string, object?>
        {
            ["deviceId"] = row.Id,
            ["hasAlias"] = !string.IsNullOrEmpty(alias),
        });
        ApplyDevicePreference(row, PreferenceFor(row.Id) with { Alias = alias });
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        searchQuery = SearchBox.Text;
        if (!loaded || disposed)
        {
            return;
        }

        // A consulta em si nao e registrada: so o fato de existir uma busca.
        logger.Debug("App.DeviceSearch.Changed", new Dictionary<string, object?>
        {
            ["hasQuery"] = !string.IsNullOrWhiteSpace(searchQuery),
        });
        RefreshRows();
    }

    private void DeviceRowMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRowViewModel row } button)
        {
            return;
        }

        var preference = PreferenceFor(row.Id);
        var pinItem = new ToggleMenuFlyoutItem { Text = "Fixar no topo", IsChecked = preference.IsPinned };
        var favoriteItem = new ToggleMenuFlyoutItem { Text = "Favorito", IsChecked = preference.IsFavorite };
        var aliasItem = new MenuFlyoutItem { Text = "Definir apelido..." };
        pinItem.Click += (_, _) => TogglePinned(row);
        favoriteItem.Click += (_, _) => ToggleFavorite(row);
        aliasItem.Click += (_, _) => _ = RunOperationAsync(() => EditAliasAsync(row));

        var flyout = new MenuFlyout();
        flyout.Items.Add(pinItem);
        flyout.Items.Add(favoriteItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(aliasItem);
        if (preference.IsPinned || preference.IsFavorite || preference.Alias is not null)
        {
            var clearItem = new MenuFlyoutItem { Text = "Remover preferências" };
            clearItem.Click += (_, _) =>
            {
                logger.Info("App.DevicePreference.Cleared", new Dictionary<string, object?> { ["deviceId"] = row.Id });
                ApplyDevicePreference(row, BluetoothDevicePreference.None);
            };
            flyout.Items.Add(clearItem);
        }

        flyout.ShowAt(button);
    }

    private async Task ShowSettingsAsync() => await RunOperationAsync(ShowSettingsCoreAsync);

    private async Task ShowSettingsCoreAsync()
    {
        var closeBehaviorBox = new ComboBox
        {
            Header = "Ao fechar a janela",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Ocultar para a bandeja (padrão)", "Sair do BTHaven" },
            SelectedIndex = AppSettings.ReadCloseBehavior() == AppCloseBehavior.Exit ? 1 : 0,
        };
        // As opcoes incluem o valor persistido mesmo quando ele nao esta entre as quatro escolhas
        // padrao: abrir e salvar uma configuracao nao relacionada nunca troca a retencao por engano.
        var retentionOptions = AppSettingsPolicy.RetentionOptionsFor(logger.RetentionFileLimit);
        var retentionBox = new ComboBox
        {
            Header = "Arquivos de log mantidos",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = retentionOptions.Select(option => $"{option} arquivos").ToArray(),
            SelectedIndex = AppSettingsPolicy.RetentionOptionIndexFor(logger.RetentionFileLimit),
        };
        var batteryHistoryToggle = new ToggleSwitch
        {
            Header = "Histórico e alertas de bateria",
            OnContent = "Ativado",
            OffContent = "Desativado (padrão)",
            IsOn = batteryHistoryEnabled,
        };

        var dialog = new ContentDialog
        {
            Title = "Configurações",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        closeBehaviorBox,
                        retentionBox,
                        batteryHistoryToggle,
                        new TextBlock
                        {
                            Text = "Histórico e alertas usam apenas leituras reais de bateria, ficam só neste computador, não fazem consultas extras e não entram nos diagnósticos. O alerta de bateria baixa usa 20%, rearma em 25% e no máximo um aviso por hora por dispositivo nesta sessão: o limite é em memória e reinicia com o aplicativo. A linha do tempo da sessão registra as mudanças resumidas de bateria em memória mesmo com este histórico desativado; desativar o histórico apaga o histórico detalhado e o estado dos alertas, mas não remove os eventos já registrados na linha do tempo.",
                            TextWrapping = TextWrapping.Wrap,
                            Style = (Style)Resources["CaptionText"],
                        },
                        new TextBlock
                        {
                            Text = "A retenção é compartilhada pelo diretório de logs: outra instância em execução passa a podar com o mesmo limite.",
                            TextWrapping = TextWrapping.Wrap,
                            Style = (Style)Resources["CaptionText"],
                        },
                    },
                },
            },
            PrimaryButtonText = "Salvar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var closeBehavior = closeBehaviorBox.SelectedIndex == 1 ? AppCloseBehavior.Exit : AppCloseBehavior.HideToTray;
        AppSettings.WriteCloseBehavior(closeBehavior);

        var retentionIndex = retentionBox.SelectedIndex;
        // Sem selecao valida (nao deveria acontecer) mantem-se o valor atual em vez de cair no primeiro.
        var retentionLimit = retentionIndex >= 0 && retentionIndex < retentionOptions.Count
            ? retentionOptions[retentionIndex]
            : AppSettingsPolicy.ClampRetentionFileLimit(logger.RetentionFileLimit);
        var retentionSaved = logger.TrySaveRetentionFileLimit(retentionLimit);
        if (retentionSaved)
        {
            logger.EnforceRetention();
        }

        SetBatteryHistoryEnabled(batteryHistoryToggle.IsOn);

        StatusInfoBar.Severity = retentionSaved ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        StatusInfoBar.Message = retentionSaved
            ? $"Configurações salvas. Retenção de logs: {logger.RetentionFileLimit} arquivos."
            : "Configurações salvas, mas a retenção de logs não pôde ser gravada no diretório compartilhado.";
        logger.Info("App.Settings.Saved", new Dictionary<string, object?>
        {
            ["closeBehavior"] = closeBehavior.ToString(),
            ["retentionFileLimit"] = retentionSaved ? logger.RetentionFileLimit : null,
            ["batteryHistoryEnabled"] = batteryHistoryEnabled,
        });
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => _ = ShowSettingsAsync();

    /// <summary>
    /// Reflete a escolha persistida na caixa do dispositivo selecionado. Restaurar nao arma nada:
    /// o handler compara com o valor persistido e o loop so arma quando a descoberta confirma um
    /// alvo presente e elegivel.
    /// </summary>
    private void RestoreReconnectPreference(BluetoothDeviceModel device)
    {
        var requested = PreferenceFor(device.Id).AutoReconnect;
        AutoReconnectCheckBox.IsChecked = requested;
        AutoReconnectCheckBox.IsEnabled = !disposed && BluetoothMediaEligibility.SupportsMediaToggle(device);
        ReconnectPreferenceText.Text = requested
            ? "Reconexão automática registrada para este dispositivo; ela arma quando a descoberta confirmar um alvo A2DP presente."
            : "Reconexão automática desativada (padrão). A escolha fica gravada por dispositivo e nunca reconecta apenas pelo id salvo.";
    }

    /// <summary>
    /// Arma a escolha persistida depois de a descoberta atual confirmar um alvo. Sem alvo
    /// confirmado nada e armado - o id gravado, sozinho, nunca abre uma conexao.
    /// </summary>
    private void ArmPersistedReconnect(BluetoothDeviceModel device, string? confirmedTargetId)
    {
        if (!PreferenceFor(device.Id).AutoReconnect
            || !BluetoothMediaReconnectPolicy.ShouldArm(requested: true, device, confirmedTargetId))
        {
            return;
        }

        _ = RunOperationAsync(async () =>
        {
            await media.SetReconnectAsync(true, device.Id, confirmedTargetId, lifetime.Token);
            logger.Info("App.A2DP.AutoReconnect.Armed", new Dictionary<string, object?>
            {
                ["deviceId"] = device.Id,
                ["targetConfirmed"] = confirmedTargetId is not null,
            });
            RecordTimeline(SessionTimelineKind.MediaAudio, device.Id, "Reconexão automática armada para o alvo confirmado");
        });
    }

    private void NoteA2dpDiscovery(int targetCount)
    {
        a2dpTargetCount = targetCount;
        a2dpFailure = null;
    }

    private void NoteA2dpFailure(Exception exception) => a2dpFailure = SetupHealthObserver.DescribeFailure(exception);

    // Falha da enumeracao passiva de transportes (a operacao explicita tem campo proprio).
    private void NoteHfpFailure(Exception exception) => hfpEnumerationFailure = SetupHealthObserver.DescribeFailure(exception);

    /// <summary>Etapa do pipeline de capacidades que falhou, para o relatorio nao culpar a errada.</summary>
    private enum CapabilityStage
    {
        A2dp,
        Hfp,
        RemoteVolume,
    }
}

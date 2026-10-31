using BTHaven.Core.Settings;

namespace BTHaven.Core.Tests;

public sealed class AppSettingsPolicyTests
{
    [Fact]
    public void Retention_defaults_to_the_existing_40_files_and_stays_bounded()
    {
        Assert.Equal(40, AppSettingsPolicy.DefaultRetentionFileLimit);
        Assert.Equal(10, AppSettingsPolicy.MinimumRetentionFileLimit);
        Assert.Equal(500, AppSettingsPolicy.MaximumRetentionFileLimit);

        Assert.Equal(AppSettingsPolicy.MinimumRetentionFileLimit, AppSettingsPolicy.ClampRetentionFileLimit(1));
        Assert.Equal(AppSettingsPolicy.MaximumRetentionFileLimit, AppSettingsPolicy.ClampRetentionFileLimit(10_000));
        Assert.Equal(40, AppSettingsPolicy.ClampRetentionFileLimit(40));
    }

    [Fact]
    public void Retention_options_are_bounded_and_include_the_default()
    {
        Assert.Contains(AppSettingsPolicy.DefaultRetentionFileLimit, AppSettingsPolicy.RetentionFileLimitOptions);
        Assert.All(
            AppSettingsPolicy.RetentionFileLimitOptions,
            option =>
            {
                Assert.InRange(option, AppSettingsPolicy.MinimumRetentionFileLimit, AppSettingsPolicy.MaximumRetentionFileLimit);
                Assert.Equal(option, AppSettingsPolicy.ClampRetentionFileLimit(option));
            });
        Assert.Equal(AppSettingsPolicy.RetentionFileLimitOptions.OrderBy(option => option), AppSettingsPolicy.RetentionFileLimitOptions);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(37)]
    [InlineData(500)]
    public void Retention_options_preserve_a_stored_value_that_is_not_a_standard_choice(int stored)
    {
        var options = AppSettingsPolicy.RetentionOptionsFor(stored);
        var index = AppSettingsPolicy.RetentionOptionIndexFor(stored);

        // O valor persistido e o que aparece selecionado: salvar o dialogo sem mexer nao o troca.
        Assert.Equal(stored, options[index]);
        Assert.All(options, option => Assert.Equal(option, AppSettingsPolicy.ClampRetentionFileLimit(option)));
        Assert.Equal(options.OrderBy(option => option), options);
        Assert.Equal(options.Distinct().Count(), options.Count);
    }

    [Fact]
    public void Retention_options_keep_the_standard_choices_and_select_them_unchanged()
    {
        foreach (var standard in AppSettingsPolicy.RetentionFileLimitOptions)
        {
            var options = AppSettingsPolicy.RetentionOptionsFor(standard);
            Assert.Equal(AppSettingsPolicy.RetentionFileLimitOptions, options);
            Assert.Equal(standard, options[AppSettingsPolicy.RetentionOptionIndexFor(standard)]);
        }

        // Um valor fora da lista padrao e apenas acrescentado, sem remover ou reordenar as escolhas.
        var custom = AppSettingsPolicy.RetentionOptionsFor(500);
        Assert.Equal(AppSettingsPolicy.RetentionFileLimitOptions.Count + 1, custom.Count);
        Assert.Equal(AppSettingsPolicy.RetentionFileLimitOptions, custom.Where(option => option != 500));
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(10_000, 500)]
    public void Retention_options_clamp_a_stored_value_outside_the_allowed_range(int stored, int expected)
    {
        var options = AppSettingsPolicy.RetentionOptionsFor(stored);
        Assert.Equal(expected, options[AppSettingsPolicy.RetentionOptionIndexFor(stored)]);
    }

    [Fact]
    public void Retention_option_index_selects_the_stored_value_for_every_input()
    {
        // Cobre toda a faixa aceita e os extremos fora dela: o indice devolvido aponta sempre para
        // o valor persistido (clampado) dentro das opcoes que o controle exibe.
        for (var stored = 1; stored <= 600; stored++)
        {
            var options = AppSettingsPolicy.RetentionOptionsFor(stored);
            var index = AppSettingsPolicy.RetentionOptionIndexFor(stored);
            Assert.InRange(index, 0, options.Count - 1);
            Assert.Equal(AppSettingsPolicy.ClampRetentionFileLimit(stored), options[index]);
        }
    }

    [Theory]
    [InlineData(null, AppCloseBehavior.HideToTray)]
    [InlineData("", AppCloseBehavior.HideToTray)]
    [InlineData("   ", AppCloseBehavior.HideToTray)]
    [InlineData("Minimize", AppCloseBehavior.HideToTray)]
    [InlineData("Exit", AppCloseBehavior.Exit)]
    [InlineData("exit", AppCloseBehavior.Exit)]
    public void Close_behavior_defaults_to_hide_to_tray(string? stored, AppCloseBehavior expected)
    {
        Assert.Equal(expected, AppSettingsPolicy.ParseCloseBehavior(stored));
    }

    [Fact]
    public void Close_behavior_round_trips_through_its_stored_text()
    {
        Assert.Equal("HideToTray", AppSettingsPolicy.FormatCloseBehavior(AppCloseBehavior.HideToTray));
        Assert.Equal("Exit", AppSettingsPolicy.FormatCloseBehavior(AppCloseBehavior.Exit));
        Assert.Equal(
            AppCloseBehavior.Exit,
            AppSettingsPolicy.ParseCloseBehavior(AppSettingsPolicy.FormatCloseBehavior(AppCloseBehavior.Exit)));
    }

    [Fact]
    public void Battery_history_is_opt_in()
    {
        Assert.False(AppSettingsPolicy.DefaultBatteryHistoryEnabled);
        Assert.False(AppSettingsPolicy.ParseBatteryHistoryEnabled(null));
        Assert.False(AppSettingsPolicy.ParseBatteryHistoryEnabled("nonsense"));
        Assert.False(AppSettingsPolicy.ParseBatteryHistoryEnabled("false"));
        Assert.True(AppSettingsPolicy.ParseBatteryHistoryEnabled("true"));
        Assert.True(AppSettingsPolicy.ParseBatteryHistoryEnabled("True"));
        Assert.Equal("False", AppSettingsPolicy.FormatBatteryHistoryEnabled(false));
        Assert.Equal("True", AppSettingsPolicy.FormatBatteryHistoryEnabled(true));
    }

    [Fact]
    public void Incoming_connections_are_on_by_default()
    {
        Assert.True(AppSettingsPolicy.DefaultAllowIncomingConnections);
        Assert.True(AppSettingsPolicy.ParseAllowIncomingConnections(null));
        Assert.True(AppSettingsPolicy.ParseAllowIncomingConnections("garbage"));
        Assert.True(AppSettingsPolicy.ParseAllowIncomingConnections("True"));
        Assert.False(AppSettingsPolicy.ParseAllowIncomingConnections("False"));
    }
}

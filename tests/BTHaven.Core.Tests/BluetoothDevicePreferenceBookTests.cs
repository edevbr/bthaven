using BTHaven.Core.Devices;

namespace BTHaven.Core.Tests;

public sealed class BluetoothDevicePreferenceBookTests
{
    [Fact]
    public void Empty_book_reports_no_preference_and_keeps_aliases_off_by_default()
    {
        var book = BluetoothDevicePreferenceBook.Empty;

        Assert.Equal(0, book.Count);
        Assert.False(book.TryGet("device-1", out _));
        Assert.Equal(BluetoothDevicePreference.None, book.For("device-1"));
        Assert.False(book.For("device-1").AutoReconnect);
        Assert.False(book.IsPinned("device-1"));
    }

    [Fact]
    public void Mutations_are_copy_on_write_and_do_not_change_the_source_book()
    {
        var original = BluetoothDevicePreferenceBook.Empty;

        var pinned = original.TogglePinned("device-1");
        var favorite = pinned.ToggleFavorite("device-1");
        var aliased = favorite.WithAlias("device-1", "Fones da Ana");

        Assert.Equal(0, original.Count);
        Assert.Equal(1, pinned.Count);
        Assert.False(original.For("device-1").IsPinned);
        Assert.True(aliased.For("device-1") is { IsPinned: true, IsFavorite: true, Alias: "Fones da Ana" });
        Assert.Null(pinned.For("device-1").Alias);
    }

    [Fact]
    public void Preference_that_holds_no_values_is_removed_from_the_book()
    {
        var book = BluetoothDevicePreferenceBook.Empty
            .WithAutoReconnect("device-1", enabled: true);

        Assert.Equal(1, book.Count);
        Assert.True(book.For("device-1").AutoReconnect);

        var cleared = book.WithAutoReconnect("device-1", enabled: false);

        Assert.Equal(0, cleared.Count);
        Assert.Equal(BluetoothDevicePreference.None, cleared.For("device-1"));
    }

    [Fact]
    public void Alias_is_trimmed_and_capped()
    {
        var book = BluetoothDevicePreferenceBook.Empty
            .WithAlias("device-1", "   ")
            .WithAlias("device-2", new string('x', 80));

        Assert.Null(book.For("device-1").Alias);
        Assert.Equal(60, book.For("device-2").Alias!.Length);
    }

    [Fact]
    public void Serialized_book_round_trips_every_value_and_stays_deterministic()
    {
        var book = BluetoothDevicePreferenceBook.Empty
            .With("device-b", new BluetoothDevicePreference { IsPinned = true, AutoReconnect = true, Alias = "Cozinha" })
            .With("device-a", new BluetoothDevicePreference { IsFavorite = true })
            .WithAlias("device\twith\nseparators", "Apelido com	tabulação e\nquebra");

        var serialized = book.Serialize();
        var parsed = BluetoothDevicePreferenceBook.Parse(serialized);

        Assert.Equal(serialized, book.Serialize());
        Assert.Equal(book.Serialize(), parsed.Serialize());
        Assert.True(parsed.For("device-b") is { IsPinned: true, IsFavorite: false, AutoReconnect: true, Alias: "Cozinha" });
        Assert.True(parsed.For("device-a") is { IsFavorite: true, AutoReconnect: false, Alias: null });
        Assert.Equal("Apelido com	tabulação e\nquebra", parsed.For("device\twith\nseparators").Alias);
        Assert.Equal(3, parsed.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("v2\nwhatever")]
    [InlineData("not-a-book")]
    [InlineData("v1\n!!!!\tPF")]
    public void Unreadable_stored_value_yields_an_empty_book(string? stored)
    {
        var book = BluetoothDevicePreferenceBook.Parse(stored);

        Assert.Equal(0, book.Count);
    }

    [Fact]
    public void Unknown_flag_letters_are_ignored_and_known_ones_are_kept()
    {
        var stored = "v1\n" + Encode("device-1") + "\tXPR\t" + Encode("Sala");

        var book = BluetoothDevicePreferenceBook.Parse(stored);

        Assert.True(book.For("device-1") is { IsPinned: true, IsFavorite: false, AutoReconnect: true, Alias: "Sala" });
    }

    [Fact]
    public void Display_name_uses_the_alias_only_when_one_was_set()
    {
        var preference = new BluetoothDevicePreference { Alias = "Fones da Ana" };

        Assert.Equal("Fones da Ana", preference.DisplayName("WH-1000XM4"));
        Assert.Equal("WH-1000XM4", BluetoothDevicePreference.None.DisplayName("WH-1000XM4"));
    }

    [Fact]
    public void Book_never_outgrows_a_local_settings_value_and_keeps_the_just_written_preference()
    {
        // Um valor do LocalSettings aceita 8 KB, ou 4.096 caracteres UTF-16.
        const int localSettingsCharacters = 4_096;
        var alias = new string('ç', 60);
        var book = BluetoothDevicePreferenceBook.Empty;
        for (var index = 0; index < 60; index++)
        {
            var deviceId = $"container:{index:00000000}-0000-0000-0000-000000000000";
            book = book.WithAlias(deviceId, alias);

            Assert.Equal(alias, book.For(deviceId).Alias);
            Assert.True(book.Serialize().Length < localSettingsCharacters);
        }

        Assert.InRange(book.Count, 10, 59);

        // O conteudo em memoria e exatamente o que o formato serializado guarda.
        var roundTripped = BluetoothDevicePreferenceBook.Parse(book.Serialize());
        Assert.Equal(book.Count, roundTripped.Count);
        Assert.Equal(book.Serialize(), roundTripped.Serialize());
    }

    private static string Encode(string value) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

namespace BTHaven.Core.Devices;

/// <summary>
/// Local preference book keyed by the real device id. It is copy-on-write so the UI can swap a
/// value without mutating a book another reader is enumerating, and it round-trips through one
/// compact string for local settings. Aliases are trimmed and length-capped here; neither the
/// alias nor the query is ever logged by this type.
/// </summary>
public sealed class BluetoothDevicePreferenceBook
{
    private const string FormatVersion = "v1";
    // A LocalSettings value holds 8 KB of UTF-16 text (4,096 characters); the margin covers its overhead.
    private const int MaxSerializedLength = 4_000;
    private const int MaxAliasLength = 60;

    private readonly Dictionary<string, BluetoothDevicePreference> entries;

    private BluetoothDevicePreferenceBook(Dictionary<string, BluetoothDevicePreference> entries) =>
        this.entries = entries;

    public static BluetoothDevicePreferenceBook Empty { get; } = new(new Dictionary<string, BluetoothDevicePreference>(StringComparer.OrdinalIgnoreCase));

    public int Count => entries.Count;

    public bool TryGet(string deviceId, out BluetoothDevicePreference preference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return entries.TryGetValue(deviceId, out preference!);
    }

    public BluetoothDevicePreference For(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return entries.TryGetValue(deviceId, out var preference) ? preference : BluetoothDevicePreference.None;
    }

    public bool IsPinned(string deviceId) => For(deviceId).IsPinned;

    /// <summary>Returns a new book with the preference stored, or removed when it holds no values.</summary>
    public BluetoothDevicePreferenceBook With(string deviceId, BluetoothDevicePreference preference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentNullException.ThrowIfNull(preference);

        var normalized = Normalize(preference);
        var next = new Dictionary<string, BluetoothDevicePreference>(entries, StringComparer.OrdinalIgnoreCase);
        if (normalized.IsEmpty)
        {
            next.Remove(deviceId);
        }
        else
        {
            next[deviceId] = normalized;
            // O limite vale tambem na memoria: sem isso um livro em execucao cresceria alem do que
            // o formato serializado guarda, e a preferencia recem-salva poderia sumir no reinicio.
            // A vitima e sempre a ultima chave em ordem Ordinal entre as outras, nunca a que
            // acabou de ser escrita, e a escolha e determinista.
            var length = FormatVersion.Length + next.Sum(pair => FormatEntry(pair).Length);
            foreach (var evicted in next
                .Where(pair => !string.Equals(pair.Key, deviceId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray())
            {
                if (length <= MaxSerializedLength)
                {
                    break;
                }

                next.Remove(evicted.Key);
                length -= FormatEntry(evicted).Length;
            }
        }

        return new BluetoothDevicePreferenceBook(next);
    }

    public BluetoothDevicePreferenceBook WithAlias(string deviceId, string? alias) =>
        With(deviceId, For(deviceId) with { Alias = alias });

    public BluetoothDevicePreferenceBook TogglePinned(string deviceId) =>
        With(deviceId, For(deviceId) with { IsPinned = !For(deviceId).IsPinned });

    public BluetoothDevicePreferenceBook ToggleFavorite(string deviceId) =>
        With(deviceId, For(deviceId) with { IsFavorite = !For(deviceId).IsFavorite });

    public BluetoothDevicePreferenceBook WithAutoReconnect(string deviceId, bool enabled) =>
        With(deviceId, For(deviceId) with { AutoReconnect = enabled });

    public string Serialize()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(FormatVersion);
        foreach (var pair in entries.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(FormatEntry(pair));
        }

        return builder.ToString();
    }

    private static string FormatEntry(KeyValuePair<string, BluetoothDevicePreference> pair) =>
        $"\n{Encode(pair.Key)}\t{FormatFlags(pair.Value)}\t{Encode(pair.Value.Alias)}";

    /// <summary>
    /// Parses a stored value, tolerating anything unexpected: an unreadable entry is dropped and a
    /// value that is not this format yields an empty book, so a corrupted setting can never keep
    /// the list from loading.
    /// </summary>
    public static BluetoothDevicePreferenceBook Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Empty;
        }

        var lines = value.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !string.Equals(lines[0].Trim(), FormatVersion, StringComparison.Ordinal))
        {
            return Empty;
        }

        var parsed = new Dictionary<string, BluetoothDevicePreference>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var fields = line.Split('\t');
            if (fields.Length < 2)
            {
                continue;
            }

            var deviceId = Decode(fields[0]);
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                continue;
            }

            var flags = fields[1];
            var alias = fields.Length > 2 ? Decode(fields[2]) : null;
            var preference = Normalize(new BluetoothDevicePreference
            {
                IsPinned = flags.Contains('P', StringComparison.Ordinal),
                IsFavorite = flags.Contains('F', StringComparison.Ordinal),
                AutoReconnect = flags.Contains('R', StringComparison.Ordinal),
                Alias = alias,
            });
            if (!preference.IsEmpty)
            {
                parsed[deviceId] = preference;
            }
        }

        return new BluetoothDevicePreferenceBook(parsed);
    }

    private static BluetoothDevicePreference Normalize(BluetoothDevicePreference preference)
    {
        var alias = preference.Alias?.Trim();
        if (string.IsNullOrEmpty(alias))
        {
            alias = null;
        }
        else if (alias.Length > MaxAliasLength)
        {
            alias = alias[..MaxAliasLength];
        }

        return preference with { Alias = alias };
    }

    private static string FormatFlags(BluetoothDevicePreference preference)
    {
        var flags = new System.Text.StringBuilder(3);
        if (preference.IsPinned)
        {
            flags.Append('P');
        }

        if (preference.IsFavorite)
        {
            flags.Append('F');
        }

        if (preference.AutoReconnect)
        {
            flags.Append('R');
        }

        return flags.ToString();
    }

    // Base64url keeps ids, aliases and separators from colliding with the line/field delimiters.
    private static string Encode(string? value) =>
        value is null ? string.Empty : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Decode(string value)
    {
        if (value.Length == 0)
        {
            return null;
        }

        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

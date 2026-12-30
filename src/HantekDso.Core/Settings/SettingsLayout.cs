using System.Globalization;
using System.Reflection;

namespace HantekDso.Core.Settings;

public sealed record SettingsField(string Name, int Offset, int Size);

/// <summary>
/// Parser for the scope's protocol.inf-style layout files. Field sizes are packed little-endian;
/// 2- and 8-byte fields are signed, 1-byte fields are unsigned.
/// </summary>
public sealed class SettingsLayout
{
    private static readonly Lazy<SettingsLayout> DefaultLazy = new(LoadDefault, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Dictionary<string, SettingsField> _byName;

    private SettingsLayout(List<SettingsField> fields, int declaredTotal)
    {
        Fields = fields;
        DeclaredTotal = declaredTotal;
        Size = fields.Count == 0 ? 0 : fields[^1].Offset + fields[^1].Size;
        _byName = fields.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
    }

    public static SettingsLayout Default => DefaultLazy.Value;
    public IReadOnlyList<SettingsField> Fields { get; }
    public int DeclaredTotal { get; }
    public int Size { get; }
    public IReadOnlyDictionary<string, SettingsField> ByName => _byName;

    public bool TryGetField(string name, out SettingsField field) => _byName.TryGetValue(name, out field!);

    public SettingsField GetField(string name) =>
        _byName.TryGetValue(name, out SettingsField? field)
            ? field
            : throw new KeyNotFoundException($"Unknown settings field '{name}'.");

    public bool Contains(string name) => _byName.ContainsKey(name);

    public long ReadField(ReadOnlySpan<byte> raw, SettingsField field)
    {
        if (field.Offset + field.Size > raw.Length)
        {
            throw new DsoFormatException($"Settings block is too short for field {field.Name} (need {field.Offset + field.Size}, got {raw.Length}).");
        }

        ReadOnlySpan<byte> slice = raw.Slice(field.Offset, field.Size);
        return Decode(slice, field.Size);
    }

    public long ReadField(ReadOnlySpan<byte> raw, string name) => ReadField(raw, GetField(name));

    public void WriteField(Span<byte> raw, SettingsField field, long value)
    {
        if (field.Offset + field.Size > raw.Length)
        {
            throw new DsoFormatException($"Settings block is too short for field {field.Name} (need {field.Offset + field.Size}, got {raw.Length}).");
        }

        Span<byte> slice = raw.Slice(field.Offset, field.Size);
        switch (field.Size)
        {
            case 1:
                if (value is < 0 or > 0xFF)
                {
                    throw new ArgumentOutOfRangeException(field.Name, value, $"Field {field.Name} is an unsigned byte (0..255).");
                }

                slice[0] = (byte)value;
                break;
            case 2:
                if (value is < short.MinValue or > short.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(field.Name, value, $"Field {field.Name} is a signed 16-bit value.");
                }

                BitConverter.TryWriteBytes(slice, unchecked((short)value));
                if (!BitConverter.IsLittleEndian)
                {
                    slice.Reverse();
                }

                break;
            case 8:
                BitConverter.TryWriteBytes(slice, value);
                if (!BitConverter.IsLittleEndian)
                {
                    slice.Reverse();
                }

                break;
            default:
                // Future layout files could contain other widths.
                if (field.Size <= 0 || field.Size > 8)
                {
                    throw new DsoFormatException($"Unsupported field width {field.Size} for {field.Name}.");
                }

                long remaining = value;
                for (int i = 0; i < field.Size; i++)
                {
                    slice[i] = (byte)(remaining & 0xFF);
                    remaining >>= 8;
                }

                break;
        }
    }

    public void WriteField(Span<byte> raw, string name, long value) => WriteField(raw, GetField(name), value);

    public static long Decode(ReadOnlySpan<byte> slice, int size)
    {
        if (size is 2 or 8)
        {
            long value = 0;
            for (int i = 0; i < size; i++)
            {
                value |= (long)slice[i] << (8 * i);
            }

            if (size == 2)
            {
                value = unchecked((short)value);
            }

            return value;
        }

        switch (size)
        {
            case 1:
                return slice[0];
            default:
            {
                if (size <= 0 || size > 8)
                {
                    throw new DsoFormatException($"Unsupported field width {size}.");
                }

                long value = 0;
                for (int i = 0; i < size; i++)
                {
                    value |= (long)slice[i] << (8 * i);
                }

                return value;
            }
        }
    }

    public static SettingsLayout LoadFromText(string text)
    {
        List<SettingsField> fields = [];
        int offset = 0;
        int declaredTotal = 0;
        bool started = false;

        using StringReader reader = new(text);
        string? raw;
        while ((raw = reader.ReadLine()) is not null)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('/'))
            {
                continue;
            }

            if (line.StartsWith("[TOTAL]", StringComparison.OrdinalIgnoreCase))
            {
                string rest = line["[TOTAL]".Length..].Trim();
                int.TryParse(rest.Split(' ', '\t')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out declaredTotal);
                continue;
            }

            if (line.StartsWith("[START]", StringComparison.OrdinalIgnoreCase))
            {
                started = true;
                continue;
            }

            if (line.StartsWith("[END]", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!started || !line.StartsWith('['))
            {
                continue;
            }

            int close = line.IndexOf(']');
            if (close < 2)
            {
                continue;
            }

            string name = line[1..close].Trim();
            string tail = line[(close + 1)..].Trim();
            string sizeToken = tail.Split(' ', '\t')[0];
            if (!int.TryParse(sizeToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) || size <= 0)
            {
                continue;
            }

            fields.Add(new SettingsField(name, offset, size));
            offset += size;
        }

        return new SettingsLayout(fields, declaredTotal);
    }

    private static SettingsLayout LoadDefault()
    {
        using Stream stream = typeof(SettingsLayout).Assembly.GetManifestResourceStream("HantekDso.Core.protocol.inf")
            ?? throw new InvalidOperationException("Embedded protocol.inf resource is missing.");
        using StreamReader reader = new(stream);
        SettingsLayout layout = LoadFromText(reader.ReadToEnd());
        if (layout.Size != layout.DeclaredTotal || layout.Size != 208)
        {
            throw new InvalidOperationException($"protocol.inf layout mismatch: parsed {layout.Size} bytes, declared {layout.DeclaredTotal}.");
        }

        return layout;
    }

    internal static SettingsLayout LoadKeys()
    {
        using Stream stream = typeof(SettingsLayout).Assembly.GetManifestResourceStream("HantekDso.Core.keyprotocol.inf")
            ?? throw new InvalidOperationException("Embedded keyprotocol.inf resource is missing.");
        using StreamReader reader = new(stream);
        return LoadFromText(reader.ReadToEnd());
    }
}

/// <summary>Raised when a protocol settings block cannot be decoded with the active layout.</summary>
public sealed class DsoFormatException : Exception
{
    public DsoFormatException(string message) : base(message) { }
}

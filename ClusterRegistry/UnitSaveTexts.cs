using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClusterRegistry;

// SE-3427: a save's long texts (body and profiles, base64) leave memory once registry.db holds them, for the units no
// node simulates: the offline ones and the kept saves of ended ones. The rest of the row stays. The stored rows are what
// they were, so an older build opens the same database.

internal sealed partial class UnitSave
{
    /// <summary>The texts, or where they are stored. Replaced as one, since callers outside the registry lock read it.</summary>
    private Texts _texts = new("", null, 0, null, null);

    private sealed record Texts(
        string? Body,
        string? Profiles,
        int BodyLength,
        int? ProfilesLength,
        (StoredSaves Store, string Table, long Key)? Stored
    );

    /// <summary>The length of <see cref="Body"/>, without reading it from the store.</summary>
    internal int BodyLength() => _texts.BodyLength;

    /// <summary>The length of <see cref="Profiles"/>, null without any, without reading it from the store.</summary>
    internal int? ProfilesLength() => _texts.ProfilesLength;

    internal bool TextsStored() => _texts.Stored != null;

    /// <summary>Drops the texts from memory: row <paramref name="key"/> of <paramref name="table"/> holds this save,
    /// committed. Under the registry lock.</summary>
    internal void LeaveTexts(StoredSaves store, string table, long key) =>
        _texts = _texts with { Body = null, Profiles = null, Stored = (store, table, key) };

    /// <summary>This save with its texts in memory; itself when it has them. Null when the store holds another save by
    /// now, which only a caller outside the registry lock can see. <paramref name="snapshot"/>: read there instead.</summary>
    internal UnitSave? TryLoaded(StoredSaves? snapshot = null)
    {
        Texts texts = _texts;
        if (texts.Stored is not { } stored)
            return this;
        UnitSave? row = (snapshot ?? stored.Store).Read(stored.Table, stored.Key);
        if (row == null || row.Stamp != Stamp || row.Sha256 != Sha256)
            return null;
        var loaded = (UnitSave)MemberwiseClone();
        loaded._texts = row._texts;
        return loaded;
    }

    /// <summary>Whether the texts are in memory or can be read from the store.</summary>
    internal bool Readable()
    {
        try
        {
            return TryLoaded() != null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal UnitSave Loaded() =>
        TryLoaded()
        ?? throw new InvalidDataException(
            $"The registry store doesn't hold the save of unit {Unit} at stamp {Stamp} any more"
        );

    /// <summary>A copy without the host copies, which change in place under the registry lock.</summary>
    internal UnitSave WithoutCopies()
    {
        var copy = (UnitSave)MemberwiseClone();
        copy.Copies = [];
        return copy;
    }
}

/// <summary>Reads saves back from registry.db on a read-only connection of its own: it sees the committed rows, also
/// while the registry writes, and needs no registry lock.</summary>
internal sealed class StoredSaves(string path) : IDisposable
{
    /// <summary>The registry's table of ended units' saves; a row of it wraps the save.</summary>
    private const string Kept = "UnitSavesKept";

    private readonly object _gate = new();
    private SqliteConnection? _db;
    private bool _disposed;

    /// <summary>A reader that keeps seeing the store as it is now, until disposed. The WAL is not truncated meanwhile,
    /// as during a backup.</summary>
    internal static StoredSaves Snapshot(string path)
    {
        var saves = new StoredSaves(path);
        try
        {
            using SqliteCommand command = saves.Open().CreateCommand();
            // The transaction gets its view with the first read.
            command.CommandText = $"BEGIN; SELECT COUNT(*) FROM \"{Kept}\" WHERE k = ''";
            command.ExecuteScalar();
            return saves;
        }
        catch
        {
            saves.Dispose();
            throw;
        }
    }

    internal UnitSave? Read(string table, long key)
    {
        lock (_gate)
        {
            using SqliteCommand command = Open().CreateCommand();
            command.CommandText = $"SELECT v FROM \"{table}\" WHERE k = $k";
            command.Parameters.AddWithValue("$k", RegistryStore.FormatKey(key));
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            // SQLite's own memory: no copy of the row on the heap besides the texts.
            ReadOnlySpan<byte> row = SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 0);
            return table == Kept
                ? JsonSerializer.Deserialize<UnitSaveKept>(row)?.Save
                : JsonSerializer.Deserialize<UnitSave>(row);
        }
    }

    /// <summary>The row's bytes as the store has them, null without the row.</summary>
    internal byte[]? Raw(string table, object key)
    {
        lock (_gate)
        {
            using SqliteCommand command = Open().CreateCommand();
            command.CommandText = $"SELECT v FROM \"{table}\" WHERE k = $k";
            command.Parameters.AddWithValue("$k", RegistryStore.FormatKey(key));
            return command.ExecuteScalar() as byte[];
        }
    }

    private SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_db != null)
            return _db;
        _db = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString()
        );
        _db.Open();
        return _db;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _db?.Dispose();
        }
    }
}

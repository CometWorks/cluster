using System.Text;
using System.Xml;
using ProtoBuf;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

// SE-2277: SANDBOX_0_0_0_.sbs and .sbsB5 written and read back one entity at a time, so a world
// bigger than the memory of its host can be converted. The XML comes out byte for byte as the
// game's serializer writes the whole sector. The game's protobuf file is one length-prefixed field
// holding the sector; here the sector's other fields come first and the streamed SectorObjects
// entries after them (a protobuf reader appends them all to the one list), written to a scratch
// file first because the length prefix is only known at the end.
internal sealed class SectorWriter : IDisposable
{
    // [ProtoMember(4)] on MyObjectBuilder_Sector.SectorObjects
    internal const int SectorObjectsField = 4;
    static readonly byte[] OpenTag = Encoding.UTF8.GetBytes("<SectorObjects>");
    static readonly byte[] CloseTag = Encoding.UTF8.GetBytes("</SectorObjects>");

    readonly string _path;
    readonly MyObjectBuilder_Sector _sector;
    readonly List<long> _ids;
    FileStream _xml,
        _pb;
    byte[] _xmlTail,
        _pbKey;

    /// <param name="sector">Everything but the streamed entities; its own SectorObjects go first.</param>
    public SectorWriter(string directory, MyObjectBuilder_Sector sector)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "SANDBOX_0_0_0_.sbs");
        _sector = sector;
        _sector.SectorObjects ??= new();
        _ids = _sector.SectorObjects.Select(x => x.EntityId).ToList();
    }

    public void Add(MyObjectBuilder_EntityBase entity)
    {
        _ids.Add(entity.EntityId);
        if (_xml == null)
        {
            // An empty list serializes as <SectorObjects />, which has nowhere to append to, so
            // the first entity goes out inside the header.
            bool first = _sector.SectorObjects.Count == 0;
            if (first)
                _sector.SectorObjects.Add(entity);
            WriteHead();
            if (first)
                return;
        }
        byte[] single = Xml(new MyObjectBuilder_Sector { SectorObjects = [entity] });
        (int start, int end) = Entries(single);
        _xml.Write(single, start, end - start);
        MyObjectBuilderSerializerKeen.Serializer.SerializeWithLengthPrefix(
            _pb,
            entity,
            typeof(MyObjectBuilder_EntityBase),
            PrefixStyle.Base128,
            SectorObjectsField
        );
    }

    /// <returns>The ids of every entity written, the sector's own ones first.</returns>
    public IReadOnlyList<long> Complete()
    {
        if (_xml == null)
            WriteHead();
        _xml.Write(_xmlTail);
        _xml.Flush(flushToDisk: true);
        _xml.Dispose();

        using (var pb = new FileStream(_path + "B5", FileMode.Create, FileAccess.Write))
        {
            pb.Write(_pbKey);
            pb.Write(Protobuf.Varint((ulong)_pb.Length));
            _pb.Position = 0;
            _pb.CopyTo(pb, 1 << 20);
            pb.Flush(flushToDisk: true);
        }
        Dispose();
        return _ids;
    }

    public void Dispose()
    {
        _xml?.Dispose();
        _pb?.Dispose();
    }

    void WriteHead()
    {
        byte[] head = Xml(_sector);
        // Without entries the document is already whole: only Complete calls this then.
        int end = _sector.SectorObjects.Count == 0 ? head.Length : Entries(head).End;
        _xml = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        _xml.Write(head, 0, end);
        _xmlTail = head[end..];

        using var pb = new MemoryStream();
        MyObjectBuilderSerializerKeen.Serializer.Serialize(pb, _sector);
        (_pbKey, int body) = Protobuf.Envelope(pb.GetBuffer().AsSpan(0, (int)pb.Length));
        _pb = new FileStream(
            _path + "B5.tmp",
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            1 << 20,
            FileOptions.DeleteOnClose
        );
        _pb.Write(pb.GetBuffer(), body, (int)pb.Length - body);
        _sector.SectorObjects.Clear();
    }

    static byte[] Xml(MyObjectBuilder_Sector sector)
    {
        using var buffer = new MemoryStream();
        MyXmlSerializerManager
            .GetSerializer(typeof(MyObjectBuilder_Sector))
            .Serialize(buffer, sector);
        return buffer.ToArray();
    }

    // The SectorObjects entries: from the line after <SectorObjects> up to the indentation of
    // </SectorObjects>, so entries cut out of several documents line up as one.
    static (int Start, int End) Entries(byte[] xml)
    {
        int open = xml.AsSpan().IndexOf(OpenTag);
        int close = xml.AsSpan().LastIndexOf(CloseTag);
        if (open < 0 || close < open)
            throw new InvalidDataException("Serialized sector has no SectorObjects element");
        int start = open + xml.AsSpan(open).IndexOf((byte)'\n') + 1;
        int end = close;
        while (end > start && xml[end - 1] == (byte)' ')
            end--;
        return (start, end);
    }
}

internal static class SectorReader
{
    /// <summary>The top-level entity ids of an XML sector, read as a stream.</summary>
    public static List<long> XmlIds(string path)
    {
        var ids = new List<long>();
        using XmlReader reader = XmlReader.Create(
            path,
            new XmlReaderSettings
            {
                IgnoreWhitespace = true,
                DtdProcessing = DtdProcessing.Prohibit,
            }
        );
        reader.MoveToContent();
        if (!reader.ReadToDescendant("SectorObjects") || reader.IsEmptyElement)
            return ids;
        reader.Read();
        while (reader.NodeType == XmlNodeType.Element)
        {
            long? id = null;
            using (XmlReader entity = reader.ReadSubtree())
            {
                entity.Read();
                while (entity.Read())
                    if (
                        entity.NodeType == XmlNodeType.Element
                        && entity.Depth == 1
                        && entity.LocalName == "EntityId"
                    )
                    {
                        id = long.Parse(entity.ReadElementContentAsString());
                        break;
                    }
            }
            ids.Add(id ?? throw new InvalidDataException("Sector object without an EntityId"));
            // Disposing the subtree left the reader on the entity's end tag.
            reader.Read();
        }
        return ids;
    }

    /// <summary>
    /// The top-level entity ids of a protobuf sector. Each SectorObjects entry is deserialized in
    /// full, one at a time; every other field is skipped.
    /// </summary>
    public static List<long> PbIds(string path)
    {
        var ids = new List<long>();
        using var stream = new BufferedStream(File.OpenRead(path), 1 << 20);
        // The sector is the one length-delimited field of the file.
        if (
            !Protobuf.TryReadVarint(stream, out ulong envelope)
            || (envelope & 7) != 2
            || (long)Protobuf.ReadVarint(stream) != stream.Length - stream.Position
        )
            throw new InvalidDataException("Not a single protobuf sector: " + path);
        while (Protobuf.TryReadVarint(stream, out ulong key))
        {
            int field = (int)(key >> 3);
            int wireType = (int)(key & 7);
            switch (wireType)
            {
                case 0:
                    Protobuf.ReadVarint(stream);
                    break;
                case 1:
                    Skip(stream, 8);
                    break;
                case 5:
                    Skip(stream, 4);
                    break;
                case 2:
                    long length = (long)Protobuf.ReadVarint(stream);
                    if (field != SectorWriter.SectorObjectsField)
                    {
                        Skip(stream, length);
                        break;
                    }
                    byte[] entry = new byte[checked((int)length)];
                    stream.ReadExactly(entry);
                    var entity =
                        MyObjectBuilderSerializerKeen.Serializer.Deserialize(
                            new MemoryStream(entry),
                            null,
                            typeof(MyObjectBuilder_EntityBase)
                        ) as MyObjectBuilder_EntityBase
                        ?? throw new InvalidDataException("Unreadable sector object in " + path);
                    ids.Add(entity.EntityId);
                    break;
                default:
                    throw new InvalidDataException(
                        $"Unexpected protobuf wire type {wireType} in {path}"
                    );
            }
        }
        return ids;
    }

    static void Skip(Stream stream, long count)
    {
        if (stream.Seek(count, SeekOrigin.Current) > stream.Length)
            throw new EndOfStreamException("Truncated protobuf field");
    }
}

internal static class Protobuf
{
    public static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        for (; value >= 0x80; value >>= 7)
            bytes.Add((byte)(value | 0x80));
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    /// <summary>The key of a message that is one length-delimited field, and where its body starts.</summary>
    public static (byte[] Key, int Body) Envelope(ReadOnlySpan<byte> message)
    {
        using var stream = new MemoryStream(message.ToArray());
        if (!TryReadVarint(stream, out ulong key) || (key & 7) != 2)
            throw new InvalidDataException("Serialized sector is not one length-delimited field");
        int keyLength = (int)stream.Position;
        if ((long)ReadVarint(stream) != stream.Length - stream.Position)
            throw new InvalidDataException("Serialized sector has fields after its body");
        return (message[..keyLength].ToArray(), (int)stream.Position);
    }

    public static ulong ReadVarint(Stream stream) =>
        TryReadVarint(stream, out ulong value)
            ? value
            : throw new EndOfStreamException("Truncated protobuf field");

    public static bool TryReadVarint(Stream stream, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                if (shift == 0)
                    return false;
                throw new EndOfStreamException("Truncated varint");
            }
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return true;
        }
        throw new InvalidDataException("Varint too long");
    }
}

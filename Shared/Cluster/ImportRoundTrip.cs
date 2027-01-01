using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// Partitioning.md 6.10: the handover round-trip gate's comparison and its governed normalizer.
/// The target re-serializes every imported entity and compares against the frozen source object
/// builders; the residual differences that survive normalization are the gate's verdict (empty =
/// the import is faithful). Exactly three classes of difference may be normalized away - order noise
/// from unordered containers (canonicalized by sorting, never erased), late-resolved fields the
/// engine writes but does not restore (erased symmetrically, no more broadly than the load path
/// justifies), and per-node DERIVED state the engine recomputes from local inputs after load, which
/// the two nodes are right to disagree about (PlayerPresenceTier; a seated character's pose is the
/// same class) - and every entry cites the engine code path that proves its class. Lives in its own
/// file so ClusterPlugin.CodecTest can link it and replay fixtures without the game.
///
/// Numeric comparison is not exact: see ValuesEqual and EpsilonFor. The pose and velocity tolerances
/// exist because a moving entity keeps moving inside its own freeze window, the safe zone countdown
/// one because those countdowns run on each node's own game clock.
/// </summary>
internal static class ImportRoundTrip
{
    private static readonly XName XsiType =
        XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "type";

    internal static List<string> Residuals(
        MyObjectBuilder_EntityBase[] source,
        MyObjectBuilder_EntityBase[] target,
        HashSet<long> displacedPilots = null
    ) => ResidualsOfDocuments(ToDocument(source), ToDocument(target), displacedPilots);

    /// <summary>
    /// The source half of the comparison, serialised and normalised ahead of time, in contiguous
    /// chunks of entities so the target half can be built and walked in parallel. The staged import
    /// builds it on a pool thread while the workers construct the entities, so the frozen window
    /// pays only the target half (compareMs p95 was 784 ms on w22 before this, half of it the source
    /// document; a 60-entity partition still paid 460-650 ms single-threaded). Chunking changes no
    /// residual path: entities are addressed by EntityId, never by ordinal. Single use:
    /// ResidualsAgainstPrepared mutates the chunks.
    /// </summary>
    internal sealed class PreparedSource
    {
        internal XDocument[] Chunks;
        internal int[] Starts;
        internal int Count;

        /// <summary>The builders the chunks were serialised from, left untouched by the comparison.</summary>
        internal MyObjectBuilder_EntityBase[] Source;
    }

    internal static int DefaultChunks(int entities) =>
        Math.Max(1, Math.Min(entities, Math.Min(8, Environment.ProcessorCount / 2)));

    internal static PreparedSource PrepareSource(
        MyObjectBuilder_EntityBase[] source,
        int chunks = 0
    )
    {
        if (chunks <= 0)
            chunks = DefaultChunks(source.Length);
        int[] starts = ChunkStarts(source.Length, chunks);
        XDocument[] documents = new XDocument[starts.Length - 1];
        System.Threading.Tasks.Parallel.For(
            0,
            documents.Length,
            index =>
            {
                XDocument left = ToDocument(
                    source.AsSpan(starts[index], starts[index + 1] - starts[index]).ToArray()
                );
                NormalizeDocument(left);
                documents[index] = left;
            }
        );
        return new PreparedSource
        {
            Chunks = documents,
            Starts = starts,
            Count = source.Length,
            Source = source,
        };
    }

    /// <summary>
    /// The SHAPE of a residual list (CH 2026-10-08 10:08, the import warm-up's constant residuals=32): which fields
    /// differ and how, without the instance - entity ids (#N) dropped from the path, digits in the message masked,
    /// the sector prefix shortened - one distinct entry per field, sorted. <paramref name="hash"/> is the first 8
    /// hex of the SHA-256 of the entries joined, so a boot whose residuals name another field (or one more, or one
    /// fewer) logs another hash, while one whose ids or values merely differ logs the same.
    /// </summary>
    internal static List<string> ResidualShape(IEnumerable<string> residuals, out string hash)
    {
        SortedSet<string> fields = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string residual in residuals)
        {
            int colon = residual.IndexOf(": ", StringComparison.Ordinal);
            string path = colon < 0 ? residual : residual.Substring(0, colon);
            string message = colon < 0 ? "" : residual.Substring(colon + 2);
            path = System
                .Text.RegularExpressions.Regex.Replace(path, "#-?[0-9]+", "")
                .Replace("MyObjectBuilder_Sector/SectorObjects/", "")
                .Replace("MyObjectBuilder_", "");
            message = System.Text.RegularExpressions.Regex.Replace(
                message,
                "[0-9]+(\\.[0-9]+)?",
                "N"
            );
            fields.Add(path + ": " + message);
        }
        List<string> shape = fields.ToList();
        hash = Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", shape))))
            .Substring(0, 8)
            .ToLowerInvariant();
        return shape;
    }

    internal static List<string> ResidualsAgainstPrepared(
        PreparedSource prepared,
        MyObjectBuilder_EntityBase[] target
    )
    {
        if (target.Length != prepared.Count)
            throw new ArgumentException(
                "Prepared source holds " + prepared.Count + " entities, target " + target.Length
            );
        List<string>[] partial = new List<string>[prepared.Chunks.Length];
        System.Threading.Tasks.Parallel.For(
            0,
            partial.Length,
            index =>
            {
                int start = prepared.Starts[index],
                    length = prepared.Starts[index + 1] - start;
                XDocument right = ToDocument(target.AsSpan(start, length).ToArray());
                NormalizeDocument(right);
                partial[index] = ResidualsOfNormalizedDocuments(
                    prepared.Chunks[index],
                    right,
                    null
                );
            }
        );
        List<string> residuals = new List<string>();
        foreach (List<string> part in partial)
        {
            foreach (string entry in part)
            {
                if (residuals.Count >= ResidualCap)
                    return residuals;
                residuals.Add(entry);
            }
        }
        return residuals;
    }

    private static int[] ChunkStarts(int count, int chunks)
    {
        chunks = Math.Max(1, Math.Min(chunks, Math.Max(1, count)));
        int[] starts = new int[chunks + 1];
        for (int index = 0; index <= chunks; index++)
            starts[index] = (int)((long)count * index / chunks);
        return starts;
    }

    /// <summary>
    /// Compares two raw serialized sector documents (a retained handover-diff dump pair replays
    /// through here unchanged). Normalizes both in place, then walks them collecting residual
    /// entries of the form "path: left != right". ClusterSeams.CorruptImportedDocument, when the test
    /// plugin has set it, perturbs the target document after normalization, so it deterministically
    /// defeats the comparison (P3-HND-03); it is null in every release deployment.
    /// </summary>
    internal static List<string> ResidualsOfDocuments(
        XDocument left,
        XDocument right,
        HashSet<long> displacedPilots = null
    )
    {
        NormalizeDocument(left);
        NormalizeDocument(right);
        if (displacedPilots != null && displacedPilots.Count > 0)
        {
            StripDisplacedPilots(left, right, displacedPilots);
        }
        return ResidualsOfNormalizedDocuments(left, right, ClusterSeams.CorruptImportedDocument);
    }

    /// <summary>
    /// T-0051: a pilot the target deliberately did not seat (the same character is already seated here in
    /// the live cockpit - see ClusterControlServer.ResolveGhostSeats) is removed from the comparison on
    /// both sides: the cockpit's pilot-derived fields and the character's entry among the cockpit's
    /// hierarchy children. Everything else about the cockpit and the grid stays validated.
    /// </summary>
    /// <summary>
    /// A displaced pilot is absent from one side by design (unseated locally, ignored or stripped on
    /// arrival), so its seat is normalised on BOTH sides by cockpit id: the side that lost the pilot
    /// still serialises the seat's pilot fields as nil elements (PilotJetpackEnabled, PilotRelativeWorld
    /// ...), and matching only the side that still names the pilot left those nils against nothing -
    /// the Earth-base blob blocked on exactly that after a stale seated copy was stripped (w29
    /// 2026-09-08 00:38, signature 0ae3b99db69dbae8).
    /// </summary>
    private static void StripDisplacedPilots(
        XDocument left,
        XDocument right,
        HashSet<long> displacedPilots
    )
    {
        // SitAnimation too: NormalizeDocument keeps it only on a seat with a Pilot, so the source still had it here and
        // the unseated target did not (SE-1557).
        string[] pilotFields =
        {
            "Pilot",
            "PilotJetpackEnabled",
            "PilotRelativeWorld",
            "PilotGunDefinition",
            "IsInFirstPersonView",
            "OxygenLevel",
            "SitAnimation",
        };
        XDocument[] both = { left, right };
        var seats = new HashSet<long>();
        // The seat is named by the legacy Pilot element OR by the cockpit's hierarchy Children - the
        // retained 29128 dumps (w29 2026-09-08 05:14) carry the pilot ONLY as a hierarchy child on
        // both sides, so matching Pilot alone found no seat and stripped nothing.
        foreach (XDocument document in both)
        foreach (XElement cockpit in document.Descendants("MyObjectBuilder_CubeBlock"))
        {
            if (!long.TryParse(cockpit.Element("EntityId")?.Value, out long cockpitId))
                continue;
            IEnumerable<XElement> embedded = cockpit
                .Elements("Pilot")
                .Concat(cockpit.Descendants("Children").Elements("MyObjectBuilder_EntityBase"));
            if (
                embedded.Any(pilot =>
                    long.TryParse(pilot.Element("EntityId")?.Value, out long pilotId)
                    && displacedPilots.Contains(pilotId)
                )
            )
                seats.Add(cockpitId);
        }
        foreach (XDocument document in both)
        {
            foreach (XElement cockpit in document.Descendants("MyObjectBuilder_CubeBlock").ToList())
                if (
                    long.TryParse(cockpit.Element("EntityId")?.Value, out long cockpitId)
                    && seats.Contains(cockpitId)
                )
                    foreach (string field in pilotFields)
                        cockpit.Elements(field).Remove();
            foreach (
                XElement child in document
                    .Descendants("Children")
                    .Elements("MyObjectBuilder_EntityBase")
                    .ToList()
            )
                if (
                    long.TryParse(child.Element("EntityId")?.Value, out long childId)
                    && displacedPilots.Contains(childId)
                )
                    child.Remove();
            // SE-1557: a hierarchy component with no children is not serialised, so the unseated target re-emits the
            // seat without it. The source's entry that the strip left empty goes too, and with it a container that held
            // nothing else (octahedron-test 2026-11-15: 96 of 222 failed validations, sebot pilots whose saved body
            // StripStaleSeatedBodies had dropped).
            foreach (XElement cockpit in document.Descendants("MyObjectBuilder_CubeBlock").ToList())
            {
                if (
                    !long.TryParse(cockpit.Element("EntityId")?.Value, out long cockpitId)
                    || !seats.Contains(cockpitId)
                )
                    continue;
                XElement container = cockpit.Element("ComponentContainer");
                if (container == null)
                    continue;
                container
                    .Element("Components")
                    ?.Elements("ComponentData")
                    .Where(data =>
                        data.Element("TypeId")?.Value == "MyHierarchyComponentBase"
                        && data.Element("Component")?.Element("Children")?.HasElements != true
                    )
                    .Remove();
                if (container.Element("Components")?.HasElements != true)
                    container.Remove();
            }
        }
    }

    private static List<string> ResidualsOfNormalizedDocuments(
        XDocument left,
        XDocument right,
        Action<XDocument, List<string>> corrupt
    )
    {
        StripLazyBlockEntityIds(left, right);
        MatchRaisedOreDetectorRanges(left, right);
        List<string> residuals = new List<string>();
        // The prepared (chunked) path passes null: a chunk is a partial document, and the caller
        // bypasses that path entirely while the seam is set.
        corrupt?.Invoke(right, residuals);
        Collect(left.Root, right.Root, left.Root?.Name.LocalName ?? "?", residuals);
        return residuals;
    }

    /// <summary>
    /// The stable identity of one residual diff: a hash over the residual paths with values stripped,
    /// so consecutive aborts of the same underlying gap carry the same signature (Orchestration.md 3.3
    /// counts them toward HandoverBlocked) while the same partition failing a different way starts a
    /// new count.
    /// </summary>
    internal static string Signature(List<string> residuals)
    {
        IEnumerable<string> paths = residuals
            .Select(entry =>
            {
                int split = entry.IndexOf(": ", StringComparison.Ordinal);
                return split < 0 ? entry : entry.Substring(0, split);
            })
            .Distinct()
            .OrderBy(path => path, StringComparer.Ordinal);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", paths)));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// A cube block's EntityId is allocated LAZILY - first interaction, a subpart, or the import
    /// path itself touching the block - so a moved grid's re-emit can carry block ids the frozen
    /// source never allocated (partition 825, 2026-08-16: two plain armor blocks gained EntityId on
    /// import, and the abort repeated to a 3600 s backoff because the source can never grow them).
    /// Strip the id only where exactly ONE side has it for the same block of the same grid: a block
    /// id that CHANGED across the handover still fails the comparison, as it must - other blocks
    /// reference each other by these ids. Runs after normalization so the positional pairing walks
    /// two identically-ordered documents.
    /// </summary>
    private static void StripLazyBlockEntityIds(XDocument left, XDocument right)
    {
        Dictionary<string, XElement> leftGrids = left.Descendants("MyObjectBuilder_EntityBase")
            .Where(grid => grid.Element("EntityId") != null && grid.Element("CubeBlocks") != null)
            .GroupBy(grid => grid.Element("EntityId").Value)
            .ToDictionary(group => group.Key, group => group.First());
        foreach (XElement rightGrid in right.Descendants("MyObjectBuilder_EntityBase"))
        {
            string id = rightGrid.Element("EntityId")?.Value;
            if (
                id == null
                || rightGrid.Element("CubeBlocks") == null
                || !leftGrids.TryGetValue(id, out XElement leftGrid)
            )
                continue;
            XElement[] leftBlocks = leftGrid.Element("CubeBlocks").Elements().ToArray();
            XElement[] rightBlocks = rightGrid.Element("CubeBlocks").Elements().ToArray();
            for (int index = 0; index < Math.Min(leftBlocks.Length, rightBlocks.Length); index++)
            {
                XElement a = leftBlocks[index].Element("EntityId");
                XElement b = rightBlocks[index].Element("EntityId");
                if (a == null != (b == null))
                    (a ?? b).Remove();
            }
        }
    }

    private static XDocument ToDocument(MyObjectBuilder_EntityBase[] entities)
    {
        using MemoryStream stream = new MemoryStream();
        try
        {
            MyXmlSerializerManager
                .GetSerializer(typeof(MyObjectBuilder_Sector))
                .Serialize(
                    stream,
                    new MyObjectBuilder_Sector { SectorObjects = entities.ToList() }
                );
        }
        catch (Exception e)
        {
            throw new InvalidDataException(
                "Cannot serialize imported handover state: " + e.GetBaseException().Message,
                e
            );
        }
        stream.Position = 0;
        return XDocument.Load(stream);
    }

    // The fields MyEntityIdRemapHelper rewrites besides the grid and block EntityIds: each
    // MyObjectBuilder_*.Remap override that calls RemapEntityId (connector, mechanical connections,
    // remote control camera, toolbar terminal items, turret controller, sub-block grids) and the id
    // lists of the emotion, event and combat controllers.
    private static readonly HashSet<string> RemappedReferences = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "ConnectedEntityId",
        "TopBlockId",
        "RotorEntityId",
        "WeldedEntityId",
        "BindedCamera",
        "BlockEntityId",
        "AzimuthId",
        "ElevationId",
        "CameraId",
        "SubGridId",
    };

    private static readonly HashSet<string> RemappedReferenceLists = new HashSet<string>(
        StringComparer.Ordinal
    )
    {
        "SelectedLCDsIds",
        "SelectedBlocks",
        "SelectedWeapons",
        "ToolIds",
    };

    /// <summary>
    /// #1245 (octahedron-1191, 2026-10-20: 4608 residual lines on 194 partitions, every one of them
    /// HandoverBlocked in the end): a projector's blueprint comes back under new entity ids. The server
    /// projector remaps its blueprint in place whenever it re-registers - MyProjectorBase.Remap from
    /// OnRegisteredToGridSystems, a grid split or an offset change, MyEntities.RemapObjectBuilder over
    /// m_originalGridBuilders - so the ids under ProjectedGrids are fresh MyEntityIdentifier allocations,
    /// reserved for the blocks a welder will build (MyBlueprintIdTracker), not the identity of anything in
    /// the world. A world reload does the same. The comparison read the grid as one missing and one extra.
    ///
    /// So a projection's ids compare by position, not by value: each grid and block EntityId under a
    /// projector's ProjectedGrids becomes its ordinal there (-1, -2, ...), and every leaf that carried one
    /// of those ids - a toolbar slot, a rotor's top, an LCD list - carries the same ordinal, so a reference
    /// that points at another block than before still fails. The remap also rewrites references that leave
    /// the blueprint (RemapEntityId allocates for any id it is given); those become "external". MultiBlockId
    /// is remapped to a random group id, so it is numbered the same way, and a grid's or block's Name is
    /// overwritten with its new id. Runs first: the sorts below key on the text these ids are part of.
    /// </summary>
    private static void CanonicalizeProjectedGridIds(XDocument document)
    {
        // SE-1557: each ProjectedGrids is numbered on its own, innermost first. A projector inside a blueprint carries its
        // own blueprint, and the source's copy of it reused the outer blueprint's ids while the target's was remapped to
        // fresh ones, so one numbering over both shifted every later ordinal (octahedron-test 2026-11-15, partition
        // 61204: "-26 != -87" on 38 blocks). An id in an inner projection that points outside it is "external" there.
        foreach (
            XElement projection in document
                .Descendants("ProjectedGrids")
                .OrderByDescending(element => element.Ancestors("ProjectedGrids").Count())
                .ToList()
        )
        {
            IEnumerable<XElement> Own(Func<XElement, bool> predicate) =>
                projection
                    .Descendants()
                    .Where(element =>
                        predicate(element)
                        && element.Ancestors("ProjectedGrids").First() == projection
                    );
            PrepareProjection(projection);
            var ordinals = new Dictionary<string, string>(StringComparer.Ordinal);
            var multiBlocks = new Dictionary<string, string>(StringComparer.Ordinal);
            List<XElement> owners = Own(element =>
                    element.Name == "MyObjectBuilder_CubeGrid"
                    || element.Name == "MyObjectBuilder_CubeBlock"
                )
                .ToList();
            foreach (XElement owner in owners)
            {
                string id = owner.Element("EntityId")?.Value;
                if (!string.IsNullOrEmpty(id) && id != "0" && !ordinals.ContainsKey(id))
                    ordinals.Add(
                        id,
                        (-(ordinals.Count + 1)).ToString(CultureInfo.InvariantCulture)
                    );
                owner.Elements("Name").Remove();
            }
            foreach (XElement leaf in Own(element => !element.HasElements).ToList())
            {
                if (ordinals.TryGetValue(leaf.Value, out string ordinal))
                    leaf.Value = ordinal;
                else if (leaf.Name == "MultiBlockId" && leaf.Value != "0")
                {
                    if (!multiBlocks.TryGetValue(leaf.Value, out ordinal))
                        multiBlocks.Add(
                            leaf.Value,
                            ordinal = (-(multiBlocks.Count + 1)).ToString(
                                CultureInfo.InvariantCulture
                            )
                        );
                    leaf.Value = ordinal;
                }
                else if (
                    (
                        RemappedReferences.Contains(leaf.Name.LocalName)
                        || RemappedReferenceLists.Contains(leaf.Parent?.Name.LocalName ?? "")
                    )
                    && long.TryParse(leaf.Value, out long reference)
                    && reference != 0
                )
                    leaf.Value = "external";
            }
        }
    }

    /// <summary>
    /// SE-1557: what the projector's clipboard does to a blueprint. MyProjectorBase.Remap (OnRegisteredToGridSystems) calls
    /// SetNewBlueprint, which hands the projector's own builders to MyGridClipboard.SetGridFromBuilders, and that edits
    /// them in place: CreatePhysics = false, every block's BuiltBy = 0 unless KeepOwnership, and each grid's position made
    /// relative to the first grid's. So one side can hold the blueprint as it was set and the other as the clipboard left
    /// it (octahedron-test 2026-11-14/15, partitions 53173, 61276, 61295: BuiltBy on every block, CreatePhysics and the
    /// first grid's world position). None of it is state: a welded block takes the welder's BuiltBy
    /// (MyProjectorBase.BuildInternal) and the projection is placed by the projector's offset and rotation. Every other
    /// field stays compared.
    /// </summary>
    private static void PrepareProjection(XElement projection)
    {
        string[] axes = { "x", "y", "z" };
        double[] origin = null;
        foreach (XElement grid in projection.Elements("MyObjectBuilder_CubeGrid"))
        {
            grid.Elements("CreatePhysics").Remove();
            grid.Element("CubeBlocks")?.Elements().Elements("BuiltBy").Remove();
            XElement position = grid.Element("PositionAndOrientation")?.Element("Position");
            if (position == null)
                continue;
            double[] value = new double[3];
            for (int axis = 0; axis < 3; axis++)
                if (
                    !double.TryParse(
                        position.Attribute(axes[axis])?.Value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out value[axis]
                    )
                )
                    value[axis] = 0;
            origin ??= value;
            for (int axis = 0; axis < 3; axis++)
                position.SetAttributeValue(
                    axes[axis],
                    (value[axis] - origin[axis]).ToString("R", CultureInfo.InvariantCulture)
                );
        }
    }

    /// <summary>
    /// A quaternion and its negation are the SAME rotation - the unit quaternions double-cover SO(3),
    /// so q and -q rotate every vector identically. The residual walk compares X/Y/Z/W element by
    /// element with an absolute epsilon, which cannot see that all four siblings flipped together: a
    /// sign flip reads as a ~1.17 difference against OrientationEpsilon of 1e-3 and aborts the
    /// handover.
    ///
    /// Observed live on w22, 2026-08-21 14:56:48 CEST, partition 4333: ONE entity of 215 came back
    /// negated, produced exactly 4 residuals (X, Y, Z, W), and aborted the transfer after 486 ms of
    /// validation. The other 20 orientations that differed in that same document were float rounding
    /// (dot = +1.000000) and were correctly tolerated.
    ///
    /// Canonicalizing the sign on BOTH documents removes the false positive without weakening the
    /// gate: a real divergence separates by metres and degrees (handover-duplicate-incarnation.md)
    /// and still fails, because canonicalization maps q and -q to the same representative and leaves
    /// every genuinely different rotation different.
    /// </summary>
    private static void CanonicalizeQuaternionSign(XDocument document)
    {
        foreach (XElement orientation in document.Descendants("Orientation"))
        {
            XElement x = orientation.Element("X"),
                y = orientation.Element("Y");
            XElement z = orientation.Element("Z"),
                w = orientation.Element("W");
            if (x == null || y == null || z == null || w == null)
                continue;
            if (
                !TryValue(x, out double xv)
                || !TryValue(y, out double yv)
                || !TryValue(z, out double zv)
                || !TryValue(w, out double wv)
            )
                continue;
            // Pick the representative by the first component that is not (near) zero, W first, so the
            // choice is deterministic and independent of which side we are looking at.
            double lead =
                Math.Abs(wv) > 1e-12 ? wv
                : Math.Abs(zv) > 1e-12 ? zv
                : Math.Abs(yv) > 1e-12 ? yv
                : xv;
            if (lead >= 0)
                continue;
            Write(x, -xv);
            Write(y, -yv);
            Write(z, -zv);
            Write(w, -wv);
        }

        static bool TryValue(XElement element, out double value) =>
            double.TryParse(
                element.Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value
            );

        static void Write(XElement element, double value) =>
            element.Value = value.ToString("R", CultureInfo.InvariantCulture);
    }

    // The vanilla skins whose AssetModifier sets a DefaultColor (Content/Data/AssetModifiers/ArmorModifiers.sbc,
    // game 1.210). Used as they are offline (no definitions loaded), and joined by any mod skin with a
    // DefaultColor once the session's definitions are loaded.
    private static readonly string[] VanillaDefaultColorSkins = { "Golden_Armor", "Silver_Armor" };
    private static HashSet<string> m_defaultColorSkins;

    private static HashSet<string> DefaultColorSkins()
    {
        HashSet<string> skins = m_defaultColorSkins;
        if (skins != null)
            return skins;
        skins = new HashSet<string>(VanillaDefaultColorSkins, StringComparer.Ordinal);
        try
        {
            Sandbox.Definitions.MyDefinitionManager definitions = Sandbox
                .Definitions
                .MyDefinitionManager
                .Static;
            if (
                definitions == null
                || definitions.Loading
                || definitions.GetAssetModifierDefinitions().Count == 0
            )
                return skins;
            foreach (
                Sandbox.Definitions.MyAssetModifierDefinition skin in definitions.GetAssetModifierDefinitions()
            )
                if (skin.DefaultColor.HasValue)
                    skins.Add(skin.Id.SubtypeName);
            m_defaultColorSkins = skins;
        }
        catch (Exception)
        {
            // Offline replay without the game's definitions: the vanilla list.
        }
        return skins;
    }

    private static void NormalizeDocument(XDocument document)
    {
        CanonicalizeProjectedGridIds(document);
        CanonicalizeQuaternionSign(document);
        document
            .Descendants("SubtypeName")
            .Where(element => string.IsNullOrEmpty(element.Value))
            .Remove();
        document.Descendants("UpdateStartOfFirstTexture").Remove();
        // A cycling panel's current slide is a clock reading, not state. MyTextPanelComponent.UpdateTexture
        // re-derives it from (ElapsedGameTime - UpdateStartOfFirstTexture) / ChangeInterval: this node's
        // session clock against the per-node stamp erased just above. Two nodes with different uptimes show
        // different slides of the same slideshow (octahedron-1191, 2026-10-20, #1216: 0 != 1, 1 != 2 ... on
        // seven partitions, every one a panel cycling 2-3 images every 1-3 s). Scoped to a panel that cycles:
        // a static panel shows the slide Init restores, so there it stays compared. The images and the
        // interval stay compared everywhere.
        document
            .Descendants("CurrentShownTexture")
            .Where(element =>
                double.TryParse(
                    element.Parent?.Element("ChangeInterval")?.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double interval
                )
                && interval > 0
            )
            .Remove();
        // The image an Emotion Controller shows is its output, not state. MyEmotionControllerComponent writes
        // the first panel of every LCD in SelectedLCDsIds from SelectedEmotionSubtype
        // (SelectedEmotionSubtype_ValueChanged), and its once-before-frame pass first resets those panels to
        // the default texture (SelectedLCDsIds_ValueChanged -> SetDefaultTexture). So an imported controller
        // can re-emit "Online" against a source showing LCD_Emote_Neutral while both sides carry the same
        // SelectedEmotionSubtype (octahedron-1191, 2026-10-20, #1216: Unknown Signal pods on ten
        // partitions). The emotion and the LCD list stay compared, so a lost emotion still fails; only the
        // first panel's image list of a driven LCD leaves the comparison.
        HashSet<string> driven = new HashSet<string>(
            document.Descendants("SelectedLCDsIds").Elements().Select(element => element.Value)
        );
        if (driven.Count > 0)
            foreach (
                XElement block in document
                    .Descendants("MyObjectBuilder_CubeBlock")
                    .Where(block => driven.Contains(block.Element("EntityId")?.Value ?? ""))
                    .ToList()
            )
                block
                    .Descendants()
                    .FirstOrDefault(element =>
                        element.Name == "MySerializedTextPanelData"
                        || element.Name == "TextPanelContent"
                    )
                    ?.Elements("SelectedImages")
                    .Remove();
        // A remote control's autopilot speed limit can be rewritten by mod code after the engine restored it.
        // MyAutopilotComponent.InitWithObjectBuilder restores AutopilotSpeedLimit in the same pass as
        // AutoPilotEnabled, FlightMode, the waypoints and the other siblings, which all round-trip. But the
        // RelativeTopSpeed mod (workshop 1359618037, RemoteControl.cs) sets every remote control's SpeedLimit
        // to its RemoteControlSpeedLimit setting (100) once the block updates, while MES had set the NPC
        // cargo ship's limit to its prefab speed (CargoShipWatcher.AutopilotToCoords). The import re-emitted
        // 100 against the source's 25 on every attempt (octahedron-1191, 2026-10-20, #1216: RivalAI remote
        // controls on THIE-* ships, 39 partitions, 14 still HandoverBlocked at the end of the run). The
        // siblings stay compared, so a lost autopilot builder still fails.
        document
            .Descendants("AutopilotSpeedLimit")
            .Where(element =>
                (string)element.Parent?.Attribute(XsiType) == "MyObjectBuilder_AutopilotComponent"
            )
            .Remove();
        document.Descendants("InventoryFlags").Remove();
        // An unconnected ship connector's master flag is dead state: MyShipConnector.Init reads IsMaster
        // only when ConnectedEntityId is set, so a block that loads unconnected reports false whatever
        // the save said. A scenario grid saved with it true otherwise fails every handover forever.
        document
            .Descendants("IsMaster")
            .Where(element => element.Parent?.Element("ConnectedEntityId") == null)
            .Remove();
        NormalizeSe2291(document);
        NormalizeSe2295(document);
        document
            .Descendants("EnabledComponents")
            .Elements("string")
            .Where(element => element.Value == "RagdollComponent")
            .Remove();
        // A text panel's colours belong to its LcdSurfaceComponent: MyTextPanel.GetObjectBuilderCubeBlock
        // nulls the block-level copies whenever that component exists, and a converted stock world's copies
        // are stale anyway - one observed block carried white here against the component's orange, and the
        // component is what renders. The component's own copies stay in the comparison and must still agree.
        document
            .Descendants()
            .Where(element =>
                element.Parent?.Name == "MyObjectBuilder_CubeBlock"
                && (
                    element.Name == "FontColor"
                    || element.Name == "BackgroundColor"
                    || element.Name == "ScriptBackgroundColor"
                    || element.Name == "ScriptForegroundColor"
                )
            )
            .Remove();
        // A skinned block's colour can belong to the skin. MyCubeBlock.UpdateSkin sets a fat block's ColorMaskHSV
        // to its skin's AssetModifier DefaultColor (ColorToHSVDX11), and MyCubeBlock.Init runs it, as does every
        // UpdateVisual. So a loaded block with such a skin has the skin's colour whatever its builder said: a DS
        // probe loaded a Golden_Armor block saved as 0.275/-0.8/-0.45 and got 0.14583/0.69412/-0.33333, which is
        // Golden_Armor's (85,76,13). The MES Wrecks-N grids carry these skins ([AssignGridSkin:...]), and their
        // source builders still had the spawn colour on a few blocks: every import re-coloured them and aborted
        // (octahedron-1191c, 2026-10-21, #1382: Wrecks-52 blocked six partitions in turn). For such a block the
        // colour derives from SkinSubtypeId, and SkinSubtypeId stays compared. So does every other block's colour.
        HashSet<string> skins = DefaultColorSkins();
        document
            .Descendants("ColorMaskHSV")
            .Where(element =>
                element.Parent?.Name == "MyObjectBuilder_CubeBlock"
                && skins.Contains(element.Parent.Element("SkinSubtypeId")?.Value ?? "")
            )
            .Remove();
        // A meteor's basis carries its size. MyMeteor.InitInternal sets PositionComp.Scale from the ore amount
        // ((Amount * Volume / VoxelDebrisModelVolume)^0.333) after base.Init placed the entity, so a loaded
        // meteor's world matrix, and the Forward/Up written from it, is that long. A meteor spawned live
        // is not: MyMeteor.SetSpawnSettings assigns a unit matrix after Init. So a shower's fresh meteors came
        // back 1.08-1.54 times as long, pointing the same way to the last digit, with identical Orientation
        // quaternions (octahedron-1191, 2026-10-20, #1253: 6 pairs, partitions 36 and 1387, |Forward|^3 /
        // Amount the same constant for all 20 meteors of one pair). Compare the direction: rescale both
        // vectors to unit length. The Orientation quaternion and the position stay compared as they are.
        foreach (
            XElement pose in document
                .Descendants("MyObjectBuilder_EntityBase")
                .Where(entity => (string)entity.Attribute(XsiType) == "MyObjectBuilder_Meteor")
                .Elements("PositionAndOrientation")
        )
        foreach (
            XElement vector in pose.Elements()
                .Where(element => element.Name == "Forward" || element.Name == "Up")
        )
            NormalizeLength(vector);
        // A grid's oxygen rooms are rebuilt by the gas system's first pressurization pass. The import did
        // take the values - MyCubeGridSystems.Init feeds them to GasSystem.Init - but GetOxygenAmount
        // returns null until m_rooms exists, so a grid validated in the same frame cannot re-emit what it
        // was just given.
        document.Descendants("OxygenRooms").Remove();
        // A grid's player-presence tier is a per-node update-rate hint, not world state a handover
        // carries. MyCubeGrid.Init does restore it from the builder on a dedicated server
        // (MyCubeGrid.cs:4442), but MyTieredUpdateSystem.ChangePlayerTier immediately re-derives it
        // from which players are near THIS node - so the source, whose players have just left, and the
        // target, whose player is right there, correctly disagree and can never converge. Same class
        // as a seated character's pose: calculated per node, so validating it compares two derivations
        // of different inputs (Viktor, 2026-08-15).
        document.Descendants("PlayerPresenceTier").Remove();
        // Same class, grid flavour: MyTieredUpdateSystem.GridPresenceUpdate -> ChangeGridTier re-derives
        // GridPresenceTier from whether any grid is present near THIS node's players, and fires it off
        // the replication/presence callbacks. First seen as a residual only with import.mode=staged
        // (w22 2026-08-21 17:21:14, partition 4853 onto a 13 s old node-5: four grids came back
        // Tier1 against a source that omitted the element; the retry 6 s later passed), because the
        // staged activate frame finalises network ids - and so lets replication react - before it
        // collects the builders, while the legacy frame collected them first. Either order is a
        // per-node derivation, never transferred state.
        document.Descendants("GridPresenceTier").Remove();
        // Third member of the same family: MyTimerComponent.TimerTickInFrames is the block's UPDATE
        // PERIOD, re-derived per node from the block's tier (MyFunctionalBlock.GetTimerTime ->
        // BlockDefinition.TieredUpdateTimes[tier], set by MyTieredUpdateSystem from how near THIS
        // node's players are). Proof it is not per-block state: in one frozen source builder the SAME
        // subtype carries three different values - SmallBlockSmallAtmosphericThrustSciFi 614x100,
        // 171x3600, 28x0 (w22 2026-08-21 21:38, partition 6849, 29 aborts with residuals only on this
        // field). The countdown itself, FramesFromLastTrigger, IS state and stays compared; only the
        // period is dropped. This supersedes the reading in
        // findings/import-entities-per-frame-resets-timer-components.md, where the 0/100/320 values
        // were read as a component re-arm rather than as tier periods.
        document.Descendants("TimerTickInFrames").Remove();
        // A SEATED character's velocity is derived from the seat, not carried state. The source
        // freezes a pilot mid-flight and emits the ship's velocity for the character (60.4/43.1/81.3
        // m/s on partition 7683, w22 2026-08-21 23:23); the target has just re-seated the same
        // character, whose body is attached to the cockpit and has not been stepped, so it emits
        // zeros. One frame later both agree again. Same family as PilotRelativeWorld above, and the
        // dominant abort class of w17. Only characters that appear as a Pilot are normalised - a free
        // character keeps its velocity validated, which is what catches a dropped physics state.
        HashSet<string> seated = new HashSet<string>(
            document
                .Descendants("Pilot")
                .Select(pilot => pilot.Element("EntityId")?.Value)
                .Where(id => !string.IsNullOrEmpty(id))
        );
        if (seated.Count > 0)
        {
            foreach (XElement pilot in document.Descendants("Pilot"))
            {
                pilot.Elements("LinearVelocity").Remove();
                pilot.Elements("AngularVelocity").Remove();
            }
            foreach (
                XElement entity in document
                    .Descendants("MyObjectBuilder_EntityBase")
                    .Where(entity => seated.Contains(entity.Element("EntityId")?.Value))
                    .ToList()
            )
            {
                entity.Elements("LinearVelocity").Remove();
                entity.Elements("AngularVelocity").Remove();
            }
        }
        // A FREE character's linear velocity is per-node derived state too. MyCharacter.Init does
        // restore it (MyCharacter.cs:3162, Physics.LinearVelocity = builder.LinearVelocity) - the
        // import carries it faithfully - but the Havok character controller re-solves the proxy's
        // velocity every step from the movement input, so a walking player captured at ~1 m/s on
        // the source reads back ~0 on the target, which has not received an input packet yet (the
        // Earth base, partitions 7870/8858, signature 4d7c94d7d80a281b: LinearVelocity x/y/z of
        // character 103753901892655110, -0.86/0.43/-0.19 vs ~0.00, 8 aborts on w22 2026-08-22).
        // The next input packet re-derives it; nothing is lost. The pose and everything else of a
        // free character stay validated. Angular velocity is left in: a character proxy has none
        // worth carrying and a mismatch there would point at a different importer fault.
        foreach (
            XElement character in document
                .Descendants("MyObjectBuilder_EntityBase")
                .Where(entity => (string)entity.Attribute(XsiType) == "MyObjectBuilder_Character")
                .ToList()
        )
            character.Elements("LinearVelocity").Remove();
        // An attachable top block's link to its base is pending, not lost, at this moment.
        // MyAttachableTopBlockBase.Init reads ParentEntityId and only calls MarkForReattach; m_parentBlock
        // - which GetObjectBuilderCubeBlock writes back - is set by the reattach itself, and FrozenUpdatePatch
        // defers that until the partition thaws and the grid is live. Comparing it here asks the target to
        // have finished work the freeze exists to postpone.
        document.Descendants("ParentEntityId").Remove();
        // SE-1416: a rotor's or hinge's LimitsActive is re-derived by every server load, so the saved value is not state.
        // MyMotorStator.Init reads it, then SetSafeAngles sets m_limitsActive = false and TryActivateLimits recomputes it
        // from the limits, the angle and RotorLock. A live stator only recomputes it on a limit change or while it has a
        // top, so a headless one keeps whatever an earlier attach left. On octahedron-test 2026-11-13 a headless
        // SmallStator (limits 2pi..2pi, angle 6.283215) saved false and imported true, and blocked partitions 36482,
        // 36511, 36513 and 36516 until a rotation drain timed out; a locked headless SmallHinge saved true and imported
        // false on 36991. The limits, the angle and the lock stay compared.
        document.Descendants("LimitsActive").Remove();
        // An NPC grid's claim timer is queued on import, not stored. MyCubeGrid.Init calls
        // RequestSetFramesElapsed, which only puts the value in m_NPCGridsChanges;
        // MyNPCGridClaimSessionComponent.UpdateAfterSimulation drains that on a 60-frame boundary, so a
        // grid validated in the import frame re-emits whatever the previous tick held - one 60-frame
        // step behind. Pending, like OxygenRooms, not lost: the session component is not an entity
        // update, so the freeze does not hold it and the value lands within the second.
        document.Descendants("NPCGridClaimElapsed").Remove();
        // T-0153. An offensive combat block's hit-and-run state stamps the frame its retreat began
        // (RunAwayStartedFrame) against the node's OWN frame counter, and carries the stamp even while
        // CurrentState is None. Two nodes never share a frame counter, so the source's stamp and the
        // value the target re-emits differ by exactly the nodes' uptime difference (w31 2026-09-15,
        // partitions 23174 and 23492: -8420675 vs -8436099, ~15 400 frames, one residual, signature
        // 5143f2dd17bf2ed7; the partition was blocked and dissolved both times). Same family as
        // TimerTickInFrames: per-node derived, nothing to restore. The state itself (CurrentState,
        // RunAwayDirection, LastPosition) stays in the comparison.
        document
            .Descendants("RunAwayStartedFrame")
            .Where(element => element.Parent?.Name == "HitAndRunState")
            .Remove();
        // A drone AI's lock on its quarry is resolved late by design. MyDroneAI.Init only keeps the id in
        // m_loadCurrentTarget; m_currentTarget - which GetObjectBuilder writes back - is filled by
        // LoadEntities, and that runs inside Update, which the freeze defers. So an imported drone
        // re-emits 0 while still holding the id it will re-acquire on its first live frame.
        document
            .Descendants("CurrentTarget")
            .Where(element => element.Parent?.Name == "AutomaticBehaviour")
            .Remove();
        // A turret's lock on what it is shooting at, same family again and the clearest case of it:
        // MyLargeTurretBase.Init parks the id in m_targetToSet, and the only thing that turns it into
        // m_targetingSystem.Target - which GetObjectBuilderCubeBlock reads back - is UpdateOnceBeforeFrame,
        // the very update FrozenUpdatePatch defers. IsShooting travels with it: the object builder only
        // carries it when PreviousControlledEntity has been resolved, which is just as late. A pirate base
        // firing at whoever triggered the handover could otherwise never be handed over at all.
        // A timer block's JustTriggered is not state, it is the question "is an update pending" -
        // MyTimerBlock.GetObjectBuilderCubeBlock writes it straight from
        // NeedsUpdate.HasFlag(BEFORE_NEXT_FRAME), and Init turns it back into that flag. Keeping updates
        // pending across a freeze is the entire purpose of FrozenUpdatePatch, so an imported timer
        // truthfully answers yes where the source, which had already run its tick, answers no.
        document
            .Descendants()
            .Where(element =>
                element.Parent?.Name == "MyObjectBuilder_CubeBlock"
                && (
                    element.Name == "Target"
                    || element.Name == "IsShooting"
                    || element.Name == "IsPotentialTarget"
                    || element.Name == "JustTriggered"
                )
            )
            .Remove();
        // SE-1557: IsPotentialTarget is the same lock's "not yet confirmed" flag (MyLargeTurretTargetingSystem). Init restores
        // it, but the lock it qualifies only arrives with the deferred m_targetToSet, and four gatling turrets came back true
        // against false (octahedron-test 2026-11-15, partitions 54809 and 55340).
        // SE-1557: a jump drive's GPS target is pending the same way. MyJumpDrive.Init parks it in m_storedJumpTarget; only
        // UpdateOnceBeforeFrame looks the GPS up and sets m_targetSync, which GetObjectBuilderCubeBlock writes back, so an
        // imported drive re-emits nil (43 of 222 failed validations on octahedron-test, 2026-11-14/15).
        document
            .Descendants("JumpTarget")
            .Where(element =>
                (string)element.Parent?.Attribute(XsiType) == "MyObjectBuilder_JumpDrive"
            )
            .Remove();
        // SE-1557: an assembler's other-mode queue does not survive any load. GetObjectBuilderCubeBlock writes each item's
        // blueprint id (m_otherQueue[i].Blueprint.Id), and Init looks it up with TryGetBlueprintDefinitionByResultId, which
        // takes a result item id, finds nothing and drops the item; a world reload loses it the same way (13 failed
        // validations on octahedron-test, 2026-11-14). Model the load: the items it cannot find go, then an empty queue.
        document
            .Descendants("OtherQueue")
            .Elements("Item")
            .Where(item =>
                item.Element("Id")?.Attribute("Type")?.Value
                == "MyObjectBuilder_BlueprintDefinition"
            )
            .Remove();
        document.Descendants("OtherQueue").Where(queue => !queue.HasElements).Remove();
        // SE-1557: a character's build planner is its identity's. MyCharacter.GetObjectBuilder writes GetIdentity().BuildPlanner
        // and Init loads the builder's only when it has one, so each node emits the planner of its own copy of the identity:
        // bot pilots came back with a planner the source did not write, or without the one it did (17 failed validations on
        // octahedron-test, 2026-11-15). Everything else about the character stays compared.
        document
            .Descendants()
            .Where(element =>
                element.Name.LocalName == "Pilot"
                || (string)element.Attribute(XsiType) == "MyObjectBuilder_Character"
            )
            .Elements("BuildPlanner")
            .Remove();
        // A character's relative dampening reference is resolved late by design, same family as
        // ParentEntityId above. MyCharacter.Init parks the id in m_relativeDampeningEntityInit
        // (MyCharacter.cs:3386); the only thing that turns it back into RelativeDampeningEntity -
        // which GetObjectBuilder writes back, or 0 when unresolved (:4061) - is
        // UpdateBeforeSimulation100 (:4347-4353), which the freeze defers. So a character validated
        // in the import frame re-emits 0 while still holding the id it will resolve on its first
        // live tick. Pending, not lost; P3-HND-02's dampener cell asserts the live half after thaw.
        document.Descendants("RelativeDampeningEntity").Remove();
        // A character's locomotion does not survive its own Init. The airborne states are lost to the
        // frozen state machine (it recomputes from the character proxy every frame, and a frozen
        // character runs no frames with live physics). The moving ground states are lost earlier and
        // more directly: MyCharacter.Init restores m_currentMovementState from the builder (:3114),
        // then JetpackComp.Init -> TurnOnJetpack(fromLoad: true) runs 140 lines later and its
        // jetpack-off branch forces any non-Standing state back to Standing
        // (MyCharacterJetpackComponent.cs:308) - nothing in that branch checks fromLoad. Either way
        // the import settles on Standing, the enum default, omitted from the XML altogether, against
        // a source that says whatever the player was doing - Falling, Flying, or RunningLeftFront
        // (partition 21/25 handover aborts, 2026-08-11: a player caught mid-run bounced the transfer
        // until a retry found them standing).
        //
        // Unlike the rest of this list, nothing needs restoring afterwards: the state machine
        // re-derives locomotion from the controlling player's input within a frame of control
        // resuming, exactly as it does after any vanilla world load. It is the comparison that is
        // wrong - for every locomotion state. Only Died and Sitting are load-bearing (a body must
        // arrive dead, a pilot seated), each preserved by its own path (LootingCounter, cockpit
        // attach), so those two stay in the comparison.
        document
            .Descendants("MovementState")
            .Where(element => element.Value is not ("Died" or "Sitting"))
            .Remove();
        // A Custom Turret Controller's IsCorrect is its rotor/turret-reference validation verdict,
        // and the server never trusts the saved value: MyTurretControlBlock.Init forces it to false
        // on the server (MyTurretControlBlock.cs:1603) and only re-validation flips it back once the
        // referenced subgrid attaches - which a frozen import has not run yet. A fully assembled
        // source (true) therefore always differs from its just-imported copy (false) until the first
        // live validation pass (Siren frigate pulls, 2026-08-11: every spawn-point pull of an
        // encounter frigate aborted on this residual). Re-derived on both sides, nothing to restore.
        document.Descendants("IsCorrect").Remove();
        // SE-1152. A warhead's countdown is clamped on load: MyWarhead.Init restores CountdownMs through
        // MathHelper.Clamp(builder.CountdownMs, 1000, 3600000). A countdown that ran out without an explosion
        // (MyWarhead.Explode does nothing in a safe zone or with weapons off, and MyWarheads has already dropped the
        // warhead) keeps IsCountingDown with CountdownMs at -1 or another value under 1000, so its import restarts
        // from 1000, as a world reload does (octahedron-test 2026-11-06, partition 4494: six NPC drone warheads,
        // "-1 != 984"). Model the clamp on both sides; the import's own ticks are WarheadClockEpsilon.
        // SE-2606. A block group names its members by position only, and MyBlockGroup.GetObjectBuilder writes every member
        // of the terminal system's group, including blocks of other grids docked by connector or rotor. MyBlockGroup.Init
        // keeps only the positions it finds a terminal block at on this grid, so a foreign member drops out of this grid's
        // copy on every load, as on a world reload; the docked grid's own copy of the group keeps it (octahedron-test
        // 2026-12-10: Kosher Moon Base "Strike" lost the connector of the drone CCP LSD 3 at -1,7,-24, 12 failed Moon
        // handovers). Keep the positions where this grid has a block.
        foreach (XElement groups in document.Descendants("BlockGroups").ToArray())
        {
            if (groups.Parent?.Element("CubeBlocks") is not { } cubeBlocks)
                continue;
            var positions = cubeBlocks
                .Elements()
                .Select(block => block.Element("Min"))
                .Select(min =>
                    (
                        (int?)min?.Attribute("x") ?? 0,
                        (int?)min?.Attribute("y") ?? 0,
                        (int?)min?.Attribute("z") ?? 0
                    )
                )
                .ToHashSet();
            groups
                .Elements("MyObjectBuilder_BlockGroup")
                .Elements("Blocks")
                .Elements("Vector3I")
                .Where(position =>
                    !positions.Contains(
                        (
                            (int?)position.Element("X") ?? 0,
                            (int?)position.Element("Y") ?? 0,
                            (int?)position.Element("Z") ?? 0
                        )
                    )
                )
                .Remove();
        }
        // SE-2606. A toolbar's SelectedSlot is staged on load: MyToolbar.Init puts it in StagedSelectedSlot and
        // GetObjectBuilder writes m_selectedSlot, which only MyToolbar.Update sets from the staged value, so a frozen
        // import re-emits nil for a cockpit whose slot was 0 (the same partition, cockpit 72057625864381829). It is the
        // pilot's highlighted slot, nothing a handover has to restore.
        document
            .Descendants("SelectedSlot")
            .Where(slot => slot.Parent?.Name.LocalName.EndsWith("Toolbar") == true)
            .Remove();
        // SE-1153. A block group with no blocks does not survive a load: MyCubeGrid.AddGroup skips a group builder
        // whose Blocks list is empty, and GetObjectBuilder writes only the groups the grid holds, so the target
        // re-emits the grid without it (octahedron-test 2026-11-06, partition 4925: an empty "Railguns" group on two
        // grids, four failed handovers to three nodes). Drop the empty groups, then a BlockGroups left with none.
        // A group that names blocks stays compared.
        document
            .Descendants("BlockGroups")
            .Elements("MyObjectBuilder_BlockGroup")
            .Where(group => group.Element("Blocks")?.HasElements != true)
            .Remove();
        document.Descendants("BlockGroups").Where(groups => !groups.HasElements).Remove();
        foreach (
            XElement countdown in document
                .Descendants("CountdownMs")
                .Where(element =>
                    (string)element.Parent?.Attribute(XsiType) == "MyObjectBuilder_Warhead"
                )
        )
            if (
                int.TryParse(
                    countdown.Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int milliseconds
                )
            )
                countdown.Value = Math.Clamp(milliseconds, 1000, 3600000)
                    .ToString(CultureInfo.InvariantCulture);
        // An inventory's item ids are per-load bookkeeping, not content: MyInventory hands out
        // m_nextItemID sequentially as stacks load, so a source whose earlier stacks were consumed
        // in play carries gapped ids (1,2,3 / next 4) that the import legitimately compacts
        // (0,1,2 / next 3) - and the frozen source never changes, so the abort repeats forever.
        // The items themselves - type, amount, document order - stay in the comparison; only the
        // counters leave it. (Partition 179, 2026-08-16: nine ItemId/nextItemId residuals blocked
        // the handover of two Visitors and the Deterrent base at escalating backoff.)
        document
            .Descendants("ItemId")
            .Where(element => element.Parent?.Name == "MyObjectBuilder_InventoryItem")
            .Remove();
        document.Descendants("nextItemId").Remove();
        // A construction stockpile item with nothing in it does not survive a load. MyConstructionStockpile.Init
        // keeps only items with Amount > 0, and MySlimBlock.GetObjectBuilderCubeBlock writes no stockpile at all
        // once it holds no items (MySlimBlock.cs:1376-1378). Live damage can leave a zero-amount item behind
        // (a camera on an NPC escort drone kept Scrap x0), so the target re-emitted the block without a
        // ConstructionStockpile, one element short, on every attempt (octahedron-1191, 2026-10-20, #1253:
        // partition 375, HandoverBlocked at the end of the run). Model the load: drop the empty items, then a
        // stockpile left with none. A stockpile that really holds components stays compared.
        document
            .Descendants("ConstructionStockpile")
            .Elements("Items")
            .Where(item =>
                !int.TryParse(
                    item.Element("Amount")?.Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int amount
                )
                || amount <= 0
            )
            .Remove();
        document
            .Descendants("ConstructionStockpile")
            .Where(stockpile => !stockpile.Elements("Items").Any())
            .Remove();
        // A gun's magazine count is a cache of its ammo inventory. MyGunBase.Init does read
        // RemainingMagazines back, but RefreshAmmunitionAmount immediately recomputes it from
        // m_user.AmmoInventory.GetItemAmount (MyGunBase.cs:1035-1057) on every server update - and forces
        // it to 0 under Creative infinite ammo, which is why Creative-rewritten lanes never saw the field
        // at all. The inventory it is derived from transfers in the same snapshot and stays fully
        // validated, so the erase is the derived-cache kind: unconditional. Found live 2026-07-31 - the
        // pirate base's partition could never hand over in the first Survival serve.
        document.Descendants("GunBase").Elements("RemainingMagazines").Remove();
        // A landing gear in ReadyToLock (magnetic, candidate in range, not locked) writes its attachment
        // candidate but never reads it back: GetObjectBuilderCubeBlock emits AttachedEntityId and the
        // pivots unconditionally whenever a candidate exists (MyLandingGear.cs:909-929), while Init
        // restores them only when IsLocked is true (:664-679) - a ReadyToLock gear re-derives them from
        // proximity on its next update, which the freeze deliberately never runs. The erase is scoped to
        // the not-locked state: a genuinely locked gear keeps all four fields in the comparison, so real
        // dock locks stay validated. Found live 2026-07-31 - a ship parked gear-down deadlocked its
        // co-location for as long as the player stayed.
        foreach (
            XElement gear in document
                .Descendants("MyObjectBuilder_CubeBlock")
                .Where(block =>
                    (string)block.Attribute(XsiType) == "MyObjectBuilder_LandingGear"
                    && block.Element("IsLocked")?.Value != "true"
                )
        )
        {
            gear.Elements("AttachedEntityId").Remove();
            gear.Elements("MasterToSlave").Remove();
            gear.Elements("GearPivotPosition").Remove();
            gear.Elements("OtherPivot").Remove();
        }
        // A cockpit nobody is sitting in cannot restore its sit animation. MyCockpit.Init reads
        // SitAnimation back only inside its Pilot != null branch (MyCockpit.cs:674-676), while
        // GetObjectBuilderCubeBlock writes m_sitAnimation out unconditionally (:1009) - and the seed
        // is chosen when a pilot sits (:2171, :2655, :2756) and never cleared when one leaves. So a
        // seat somebody has used and left keeps a stale non-zero seed that the import drops to 0, and
        // its partition can never hand over again (partitions 84 and 89, 2026-08-12: every Visitor a
        // test pilot had flown and climbed out of blocked its platform's handover permanently, one
        // residual each). Same class as the unconnected connector's master flag above, and scoped the
        // same way: an occupied cockpit keeps the field in the comparison, because there Init does
        // restore it.
        foreach (
            XElement cockpit in document
                .Descendants("MyObjectBuilder_CubeBlock")
                .Where(block => block.Element("Pilot") == null)
        )
            cockpit.Elements("SitAnimation").Remove();
        // A damaged armor block's name is an identity echo, not state. Once damage drops an armor
        // block below its edge-model threshold it carries a MyCubeBlock wrapper: live damage creates
        // it bare (MySlimBlock.cs:2117), while the import's load path builds it through Init
        // (MySlimBlock.cs:1220,1226), and MyCubeBlock.Init names an unnamed block after its EntityId
        // (MyCubeBlock.cs:768-770), which GetObjectBuilderCubeBlock then writes back unconditionally
        // (MyCubeBlock.cs:876). So the target re-emits Name == EntityId against a source with no Name
        // at all. Erase exactly that echo - a genuinely named block still compares.
        document
            .Descendants("Name")
            .Where(element =>
                element.Parent?.Name.LocalName == "MyObjectBuilder_CubeBlock"
                && element.Value == element.Parent.Element("EntityId")?.Value
            )
            .Remove();
        // An empty gas tank does not stay empty across an Init. MyGasTank.Init tops a zero FilledRatio up
        // to 0.5 when IsCreativeModeEnabled - which is true in a survival world too, for an NPC-owned
        // NPC-spawned grid. So a pirate base's drained oxygen tank re-emits 0.5 against the source's 0 and
        // its partition can never hand over, which is what kept the C1/D1 cluster pinned. Unlike the rest
        // of this list the rewrite is deliberate and permanent, but it is also exactly what a world reload
        // does to that block, so the import is a faithful continuation and the comparison is what is wrong.
        // Model the rewrite rather than dropping the field: a tank that really lost its gas still fails.
        foreach (XAttribute attribute in document.Descendants().Attributes())
            NormalizeNumber(attribute);
        // Keep the original fixed-point quantities so rounding cannot move an item across 0.01.
        foreach (XElement element in document.Descendants().Where(element => !element.HasElements))
            if (element.Name != "Amount" || element.Parent?.Name != "MyObjectBuilder_InventoryItem")
                NormalizeNumber(element);
        foreach (
            XElement filled in document
                .Descendants("FilledRatio")
                .Where(element => element.Value == "0")
        )
            filled.Value = "0.5";
        // A seated character's world pose is derived, not stored. MyCockpit.Init re-attaches the saved
        // pilot (MyCockpit.cs:1128) through AttachPilot, which overwrites the character's world matrix
        // with the cockpit's own (MyCockpit.cs:2197-2199) before PlacePilotInSeat positions it - so the
        // imported pilot re-emits a pose recomputed from the seat in single precision, ~1e-4 off the
        // captured one, and a partition with a player in any seat could never hand over (partition 26,
        // 2026-08-09). The seat reference is the authoritative fact; the pose is rebuilt wherever the
        // unit lands. Erase it from every embedded character - the legacy Pilot element and the
        // hierarchy Children copy both carry the same character OB - while a top-level (unseated)
        // character's pose and everything else on the embedded character stay validated.
        // A seated character's InScene flag is pending, not lost, at this moment - the same deferral
        // as the turret Target above, on the same update. MyCockpit.Init only parks the saved pilot:
        // CreateFromObjectBuilder (not ...AndAdd, so never in scene), m_savedPilot/m_defferAttach
        // (MyCockpit.cs:689-694); the only thing that seats it - AttachPilot, which is what puts the
        // character in the scene - is UpdateOnceBeforeFrame (MyCockpit.cs:1113-1131), the very update
        // FrozenUpdatePatch defers until the partition thaws. So an imported occupied cockpit re-emits
        // its pilot's PersistentFlags without InScene against a live source that has it, one residual,
        // and the abort repeats forever because every retry re-imports and re-validates inside a single
        // frozen frame (partitions 1319/1525, w14, 2026-08-18: every rotation drain of a partition with
        // a seated pilot aborted, and the freeze/thaw retry cycles ejected live pilots fleet-wide).
        // Strip exactly the InScene token from embedded characters on both sides - the pilot's
        // presence, identity and every other field stay validated; a dropped pilot still fails.
        foreach (
            XElement character in document
                .Descendants()
                .Where(element =>
                    element.Parent?.Name.LocalName != "SectorObjects"
                    && (
                        element.Name.LocalName == "Pilot"
                        || (string)element.Attribute(XsiType) == "MyObjectBuilder_Character"
                    )
                )
        )
        {
            character.Elements("PositionAndOrientation").Remove();
            foreach (XElement flags in character.Elements("PersistentFlags"))
                flags.Value = string.Join(
                    " ",
                    flags.Value.Split(' ').Where(token => token != "InScene")
                );
        }
        // Same class for the air any character reports, seated or free. MyCharacterOxygenComponent.UpdateOxygen
        // overwrites EnvironmentOxygenLevel every 100 frames from where the character is: the pressurized seat's fill
        // level (MyCharacterOxygenComponent.cs:351), else GetOxygenInPoint and the airtight room of a grid around it.
        // A just-imported grid has no rooms yet (see OxygenRooms above), so a free character in a pressurized room
        // re-emitted 0 against 0.99324 (SE-1154, octahedron-test 2026-11-06, partition 5774). The seat's own
        // OxygenLevel and the character's suit stay compared (SeatOxygenEpsilon, SuitGasEpsilon).
        document
            .Descendants()
            .Where(element =>
                element.Name.LocalName == "Pilot"
                || (string)element.Attribute(XsiType) == "MyObjectBuilder_Character"
            )
            .Elements("EnvironmentOxygenLevel")
            .Remove();
        // A grid's deformation skeleton is a map keyed by bone position, so the same dents come back in
        // whatever order the imported grid's hash map enumerates - identical bones, different sequence,
        // and the comparison is positional. Sorting is what makes the comparison about the bones rather
        // than about the order vanilla happened to emit them in. Runs after NormalizeNumber so the sort
        // key is the normalized text.
        foreach (XElement skeleton in document.Descendants("Skeleton"))
        {
            XElement[] bones = skeleton
                .Elements("BoneInfo")
                .OrderBy(
                    bone => bone.ToString(SaveOptions.DisableFormatting),
                    StringComparer.Ordinal
                )
                .ToArray();
            skeleton.Elements("BoneInfo").Remove();
            skeleton.Add(bones);
        }
        // T-0290 (w33 2026-09-29 11:05, first start with Workshop mods): a mod's `Entity.Storage = new
        // MyModStorageComponent()` goes through MyEntity.Storage's setter, Components.Add<MyModStorageComponentBase>,
        // so the source serialises the entry under the BASE type's key; the import registers the same component
        // under its own type, and the target emits TypeId MyModStorageComponent. Same component, same data, and
        // MyEntity.Storage finds it under either key (MyEntity.OnComponentAdded, IsAssignableFrom). Every grid a
        // storage-using mod touched failed its handover on this key alone (P215809, P215846). One spelling.
        foreach (
            XElement typeId in document
                .Descendants("TypeId")
                .Where(element =>
                    element.Parent?.Name == "ComponentData"
                    && element.Value == "MyModStorageComponentBase"
                )
                .ToArray()
        )
            typeId.Value = "MyModStorageComponent";
        // Modular Encounters Systems stamps its NPC record with the writing node's game clock: NpcData.Update sets
        // LastChangeToData (ProtoMember 25) to MyAPIGateway.Session.GameDateTime before it saves the record into the
        // grid's storage, and nothing in MES reads the stamp back (only NpcData.ToString prints it). A node whose
        // MES re-saves the record while the import adds the grid re-emits its own clock against the source's
        // (octahedron-1191, 2026-10-20, #1253: 15 records in 3 transfers, each to the node that had released the
        // same grids 2-3 s before, the retry 4-5 s later clean; on one target node the stamps of two aborts lie
        // exactly the wall time apart that separates them). Every other field of the record matched. Drop only
        // that field; the rest of the record, and every other mod's storage, stays compared byte for byte.
        foreach (
            XElement value in document
                .Descendants("item")
                .Where(item =>
                    item.Parent?.Name == "dictionary" && item.Element("Key")?.Value == MesNpcDataKey
                )
                .Elements("Value")
        )
            if (TryRemoveProtobufField(value.Value, MesLastChangeToDataField, out string stripped))
                value.Value = stripped;
        // A block's component container is a Dictionary<Type, ...> (MyComponentContainer.cs:13), so a
        // fresh import re-emits its ComponentData entries in whatever order the new map enumerates - a
        // cockpit's MyInventoryBase and MyMultiTextPanelComponent legitimately come back swapped.
        // Identical entries, different sequence: same disease as the Skeleton bones, same cure. Runs
        // after NormalizeNumber so the sort key is the normalized text. Found live 2026-07-31; re-landed
        // here through the tested-change protocol after unblocking that debug session as a hotfix.
        foreach (
            XElement components in document
                .Descendants("Components")
                .Where(element => element.Parent?.Name == "ComponentContainer")
        )
        {
            XElement[] entries = components
                .Elements("ComponentData")
                .OrderBy(
                    entry => entry.ToString(SaveOptions.DisableFormatting),
                    StringComparer.Ordinal
                )
                .ToArray();
            components.Elements("ComponentData").Remove();
            components.Add(entries);
        }
    }

    private static void NormalizeLength(XElement vector)
    {
        double[] parts = new double[3];
        string[] axes = { "x", "y", "z" };
        for (int i = 0; i < 3; i++)
            if (
                !double.TryParse(
                    vector.Attribute(axes[i])?.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out parts[i]
                )
            )
                return;
        double length = Math.Sqrt(parts[0] * parts[0] + parts[1] * parts[1] + parts[2] * parts[2]);
        if (length < 1e-9)
            return;
        for (int i = 0; i < 3; i++)
            vector.SetAttributeValue(
                axes[i],
                (parts[i] / length).ToString("R", CultureInfo.InvariantCulture)
            );
    }

    private const string MesNpcDataKey = "29ffd684-13d7-4045-bf76-cd48bf80e36a";
    private const int MesLastChangeToDataField = 25;

    /// <summary>ToolCore (workshop 3040438530) block storage: SessionFields.CompDataGuid, a ToolRepo message.</summary>
    internal const string ToolCoreCompDataKey = "75bbb4f5-4fb9-4230-aaaa-bb79c9811618";
    private const int ToolCoreActivatedField = 1;

    /// <summary>
    /// SE-2291 (octahedron-test, 2026-12-05): fields a load re-derives, so no target can re-emit what the source wrote.
    /// Each one failed every handover of the partitions holding a player's AI drones. Two of them, a few hundred meters
    /// apart on different nodes and both HandoverBlocked, could not be co-located, and the player next to a drone saw only
    /// its impostor.
    /// </summary>
    private static void NormalizeSe2291(XDocument document)
    {
        foreach (XElement block in document.Descendants("MyObjectBuilder_CubeBlock"))
        {
            string type = (string)block.Attribute(XsiType);
            // MyOffensiveCombatBlock.Init clamps the saved scan interval to [5, 60] s, but the ingame and ModAPI setter
            // (UpdateTargetInterval) does not, so a PB that sets 1 leaves a block that saves 1 and loads as 5. Compare what
            // Init makes of it. A saved 0 loads as the definition's default, which the gate cannot see, so it stays as is.
            if (type == "MyObjectBuilder_OffensiveCombatBlock")
            {
                XElement interval = block.Element("UpdateTargetInterval");
                if (int.TryParse(interval?.Value, out int seconds) && seconds != 0)
                    interval.Value = Math.Min(Math.Max(seconds, 5), 60)
                        .ToString(CultureInfo.InvariantCulture);
            }
            // A rotor wraps its angle into [0, 2π) in its own update (MyMotorStator, MoveUp and MoveDown), and a load
            // does it again. An unlimited rotor frozen just past a full turn wrote 6.32727 and came back as 0.04408; a
            // rotor with limits 0..0 frozen at 6.28319 came back as 0. Either is the same pose, so compare the angle
            // modulo a full turn.
            if (
                (
                    type == "MyObjectBuilder_MotorStator"
                    || type == "MyObjectBuilder_MotorAdvancedStator"
                )
                && block.Element("CurrentAngle") is XElement angle
                && double.TryParse(
                    angle.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double radians
                )
                && !double.IsNaN(radians)
                && !double.IsInfinity(radians)
            )
            {
                double wrapped = radians % (2 * Math.PI);
                if (wrapped < 0)
                    wrapped += 2 * Math.PI;
                if (2 * Math.PI - wrapped < 1e-4)
                    wrapped = 0;
                angle.Value = wrapped.ToString("R", CultureInfo.InvariantCulture);
            }
        }
        // A playing sound block saves a wall-clock reading: MySoundBlock writes the Stopwatch time since the sound started,
        // and Init sets the start back from the saved value cut to whole seconds. The target re-emits that plus the time
        // the import took (968.72 against 968.51 on a drone's looping sound). The cue, loop period and IsPlaying stay
        // compared.
        document
            .Descendants("ElapsedSoundSeconds")
            .Where(element =>
                (string)element.Parent?.Attribute(XsiType) == "MyObjectBuilder_SoundBlock"
            )
            .Remove();
        // An occupied ship controller or AI flight block is stamped with the node's own frame counter
        // (MySession.GameplayFrameCounter in MyShipController and MyAutopilotComponent), and an autopilot the import
        // switches back on stamps it again. Two nodes count frames from different starts, so the stamps never agree;
        // they only order the controllers of one grid on one node.
        document
            .Descendants("OccupiedAt")
            .Where(element => element.Parent?.Name == "MyObjectBuilder_CubeBlock")
            .Remove();
        // RelatedMatrixCurrent is the related entity's live world matrix whenever that entity is loaded, and a target grid
        // keeps moving after the freeze. The waypoint's own matrix, coords, related entity and world offset stay compared:
        // the offset used to load as 0 (864.9 against 0 on an Offensive Combat orbit waypoint) until MyAutopilotWaypointPatch
        // (SE-2248) made the load restore it, so a lost offset fails the gate again.
        foreach (
            XElement waypoint in document
                .Descendants("MyObjectBuilder_AutopilotWaypoint")
                .Where(waypoint =>
                    waypoint.Element("RelatedEntityId")?.Value is string id && id != "0"
                )
        )
            waypoint.Elements("RelatedMatrixCurrent").Remove();
        // ToolCore's ToolComp.Activated setter refuses true unless the block is already functional, powered and enabled.
        // A load reads the storage before the grid's power is up, so an active tool always loads inactive, as it does
        // on a server restart. Drop that one field of ToolCore's record; mode, action, targets and colour stay compared.
        foreach (
            XElement value in document
                .Descendants("item")
                .Where(item =>
                    item.Parent?.Name == "dictionary"
                    && item.Element("Key")?.Value == ToolCoreCompDataKey
                )
                .Elements("Value")
        )
            if (TryRemoveProtobufField(value.Value, ToolCoreActivatedField, out string stripped))
                value.Value = stripped;
    }

    /// <summary>
    /// SE-2295 (octahedron-test, 2026-12-05): more fields a load re-derives, found by replaying the 190 live handover-diff
    /// pairs since the 0.3.46 deploy after SE-2291. Each failed every handover of its partition (16 pairs on 6 partitions).
    /// </summary>
    private static void NormalizeSe2295(XDocument document)
    {
        // An expired safe zone upkeep countdown. A frozen source writes the time since the deadline as a negative UpkeepTime
        // (-619546 to -4476762 ms on three stations), but the import restores the zone with Math.Max(0, ...) of it
        // (BlockSafeZones.Restore) and writes that credit while the zone waits for power. Below zero the vanilla component
        // only checks whether it can renew the upkeep, however far below, so every negative countdown is the same state as
        // 0. A positive countdown stays compared within SafeZoneClockEpsilon.
        foreach (
            XElement upkeep in document
                .Descendants("UpkeepTime")
                .Where(element =>
                    (string)element.Parent?.Attribute(XsiType)
                    == "MyObjectBuilder_SafeZoneComponent"
                )
        )
            if (
                double.TryParse(
                    upkeep.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double milliseconds
                )
                && milliseconds < 0
            )
                upkeep.Value = "0";
        foreach (
            XElement grid in document
                .Descendants()
                .Where(element => element.Element("Handbrake") != null)
        )
        {
            XElement blocks = grid.Element("CubeBlocks");
            if (blocks == null || grid.Element("Handbrake").Value != "true")
                continue;
            // A grid's handbrake holds only while one of its own suspensions has parking enabled:
            // MyGridWheelSystem.TrySetHandbrake turns it off when HandbrakeWheelCount is 0, and MyCubeGridSystems.Init runs
            // it after the blocks are registered. Nothing turns it off when the last such wheel goes, so a grid that lost
            // its suspensions keeps saving true and loads as false (a 192-block miner with only the wheel tops left,
            // 4 pairs).
            bool parking = blocks
                .Elements("MyObjectBuilder_CubeBlock")
                .Any(block =>
                    (string)block.Attribute(XsiType) == "MyObjectBuilder_MotorSuspension"
                    && block.Element("IsParkingEnabled")?.Value != "false"
                );
            if (!parking)
                grid.Element("Handbrake").Remove();
        }
        // On a server MyReactor.Init sets Capacity from the fuel in its inventory (RefreshRemainingCapacity) after the
        // fueled producer restored the saved one. The capture clamps that inventory to what loads (SE-1155) but the saved
        // Capacity still holds the unclamped amount, one float step apart (461538.5 against 461538.47 on a station
        // reactor). The inventory stays compared, so the reactor's Capacity carries nothing the gate does not see.
        // Hydrogen engines restore theirs and stay compared.
        document
            .Descendants("Capacity")
            .Where(element =>
                (string)element.Parent?.Attribute(XsiType) == "MyObjectBuilder_Reactor"
            )
            .Remove();
    }

    /// <summary>
    /// SE-2295: the old full ranges of the vanilla ore detectors, by subtype. The Octahedron mod (OreDetectorRange, SE-1597)
    /// raises the definitions to 250 m and moves any detector it finds at the old full range to the new one, on every
    /// grid a server adds, so a load does too.
    /// </summary>
    private static readonly Dictionary<string, double> VanillaOreDetectorRanges = new Dictionary<
        string,
        double
    >(StringComparer.Ordinal)
    {
        ["LargeOreDetector"] = 150,
        ["SmallBlockOreDetector"] = 50,
    };

    /// <summary>
    /// SE-2295: an ore detector the source holds at its subtype's old full range and the import re-emits at a larger one.
    /// The mod's migration runs on whole grids, so a detector welded from an old projection keeps the old full range until
    /// the next load lifts it (150 against 250 on a projector-built ship, 2 pairs). The source takes the target's value
    /// there; any other range, a smaller target one included, stays compared. Pairwise because the raised maximum is a
    /// session definition that an offline replay does not have.
    /// </summary>
    private static void MatchRaisedOreDetectorRanges(XDocument left, XDocument right)
    {
        Dictionary<string, XElement> targetBlocks = new Dictionary<string, XElement>(
            StringComparer.Ordinal
        );
        foreach (XElement grid in right.Descendants("MyObjectBuilder_EntityBase"))
        foreach (XElement block in OreDetectors(grid))
            targetBlocks.TryAdd(block.Element("EntityId").Value, block);
        if (targetBlocks.Count == 0)
            return;
        foreach (XElement grid in left.Descendants("MyObjectBuilder_EntityBase"))
        foreach (XElement block in OreDetectors(grid))
        {
            XElement radius = block.Element("DetectionRadius");
            if (
                radius == null
                || !VanillaOreDetectorRanges.TryGetValue(
                    block.Element("SubtypeName")?.Value ?? "",
                    out double old
                )
                || !double.TryParse(
                    radius.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double source
                )
                || Math.Abs(source - old) >= 0.01
                || !targetBlocks.TryGetValue(block.Element("EntityId").Value, out XElement target)
                || target.Element("SubtypeName")?.Value != block.Element("SubtypeName")?.Value
                || !double.TryParse(
                    target.Element("DetectionRadius")?.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double raised
                )
                || raised <= old
            )
                continue;
            radius.Value = target.Element("DetectionRadius").Value;
        }

        static IEnumerable<XElement> OreDetectors(XElement grid) =>
            grid.Element("CubeBlocks")
                ?.Elements("MyObjectBuilder_CubeBlock")
                .Where(block =>
                    (string)block.Attribute(XsiType) == "MyObjectBuilder_OreDetector"
                    && block.Element("EntityId") != null
                )
            ?? Enumerable.Empty<XElement>();
    }

    /// <summary>
    /// A base64 protobuf message without the top-level field <paramref name="field"/>. False, and the value left
    /// alone, when the text is not a well-formed message, so a value the walk cannot read stays compared whole.
    /// </summary>
    internal static bool TryRemoveProtobufField(string base64, int field, out string stripped)
    {
        stripped = null;
        byte[] data;
        try
        {
            data = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return false;
        }
        using MemoryStream kept = new MemoryStream(data.Length);
        if (
            !TryWalkProtobuf(
                data,
                (found, start, _, end) =>
                {
                    if (found != field)
                        kept.Write(data, start, end - start);
                }
            )
        )
            return false;
        stripped = Convert.ToBase64String(kept.ToArray());
        return true;
    }

    /// <summary>
    /// Calls <paramref name="visit"/> for each top-level field of a protobuf message: the field's number, where it
    /// starts, where its value starts (after the length of a string or message) and where it ends. False when the
    /// message is not well-formed.
    /// </summary>
    internal static bool TryWalkProtobuf(byte[] data, Action<int, int, int, int> visit)
    {
        int index = 0;
        while (index < data.Length)
        {
            int start = index;
            if (!TryReadVarint(data, ref index, out ulong key))
                return false;
            int payload = index;
            ulong skip;
            switch (key & 7)
            {
                case 0:
                    if (!TryReadVarint(data, ref index, out _))
                        return false;
                    skip = 0;
                    break;
                case 1:
                    skip = 8;
                    break;
                case 2:
                    if (!TryReadVarint(data, ref index, out skip))
                        return false;
                    payload = index;
                    break;
                case 5:
                    skip = 4;
                    break;
                default:
                    return false;
            }
            if (skip > (ulong)(data.Length - index))
                return false;
            index += (int)skip;
            visit((int)(key >> 3), start, payload, index);
        }
        return true;

        static bool TryReadVarint(byte[] bytes, ref int position, out ulong value)
        {
            value = 0;
            for (int shift = 0; shift < 64 && position < bytes.Length; shift += 7)
            {
                byte next = bytes[position++];
                value |= (ulong)(next & 0x7F) << shift;
                if ((next & 0x80) == 0)
                    return true;
            }
            return false;
        }
    }

    private static void NormalizeNumber(XObject value)
    {
        string text = value is XAttribute attribute ? attribute.Value : ((XElement)value).Value;
        string normalized = NormalizeNumberText(text);
        if (text == normalized)
            return;
        if (value is XAttribute targetAttribute)
            targetAttribute.Value = normalized;
        else
            ((XElement)value).Value = normalized;
    }

    private static string NormalizeNumberText(string text)
    {
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
            return text;
        if (
            !double.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double number
            )
        )
            return text;
        return Math.Round(number, 5).ToString("0.#####", CultureInfo.InvariantCulture);
    }

    // The comparison walks text, so every number had to agree character for character, and one class
    // of state cannot: a character's position lives in its single-precision Havok proxy, and Init reads it
    // back before any freeze can intervene - the imported character lands some ten micrometres from the
    // exported one while every grid in the same partition round-trips bit-exact. Rounding alone does not
    // answer that, because rounding is a quantizer and not a tolerance: two values a picometre apart still
    // fall either side of a boundary. So compare numbers as numbers. The floor is Normalize's own 1e-5
    // quantum - and it must be strictly MORE than that quantum, not equal to it. Normalize rounds to five
    // decimals before this runs, so two values three parts in a hundred million apart, either side of a
    // rounding boundary, arrive here a full quantum apart: a grid's float Up vector re-derived from the
    // imported matrix does exactly that. A floor of 1e-5 rejected them, because 0.48502 - 0.48501 is
    // 1.0000000000287e-05 in binary and not the 1e-5 it reads as. Two quanta clears the boundary with
    // room for the float error on top. Above the floor the bound is relative, which stays orders of
    // magnitude tighter than any state change worth catching.
    /// <summary>
    /// The pose tolerance (Viktor, 2026-08-15: "accept the minor difference in pose during handover,
    /// don't hold up everything else"). PositionAndOrientation is the one field a moving entity keeps
    /// changing while the handover runs, and the general 2e-5 is an order of magnitude tighter than
    /// the drift a rotating grid accumulates inside its own freeze window - the Monolith aborted every
    /// handover it was ever offered on differences of 1e-4 to 3e-4 in its orientation basis.
    ///
    /// It applies to the ORIENTATION BASIS ONLY - Forward, Up and Orientation - and deliberately not
    /// to Position, which stays on the general tolerance: the drift observed is angular (a grid
    /// turning), a position that has moved is a different and more serious claim, and "a free
    /// character's pose stays validated" in CodecTest asserts exactly that on a 1.3e-4 Position
    /// difference.
    ///
    /// 1e-3 on a normalized basis vector is about 0.06 degrees, far below anything a real divergence
    /// produces: a duplicate incarnation separates by metres and degrees and keeps growing
    /// (handover-duplicate-incarnation.md), so it still fails the gate.
    /// </summary>
    private const double OrientationEpsilon = 1e-3;

    /// <summary>
    /// Velocity tolerance, same argument as the pose one. A body that is nominally at rest keeps a
    /// jitter of a fraction of a millimetre per second, and the source freezes it a few milliseconds
    /// before the target re-emits it. Partition 7178 (w22, 2026-08-21 22:16, presync OFF, so this is
    /// the plain staged path) aborted on a standing character's LinearVelocity differing by 3.5e-4 to
    /// 1.6e-3 m/s - the only velocity residuals in 1111 residual lines that day. 1e-2 m/s clears them
    /// six times over and is still two orders of magnitude below anything a player could see; a real
    /// divergence (a duplicate incarnation, a dropped physics state) separates by whole m/s.
    /// </summary>
    private const double VelocityEpsilon = 1e-2;

    /// <summary>
    /// Safe zone block countdowns, in milliseconds. MySafeZoneComponent writes UpkeepTime and
    /// ActivationTime as its deadline minus MySandboxGame.TotalGamePlayTimeInMilliseconds, and Init adds
    /// the node's own clock back. So the target re-emits the value its import restored, less the game
    /// time that passed between that Init and the validation: North Station on the bench (SE1-0114,
    /// 2026-10-11) came back 117 ms further down its countdown than the frozen source, and every station
    /// with a safe zone block failed every handover on those two residuals. A countdown off by a few
    /// seconds is not lost state; a dropped or reset one differs by minutes or by the whole value.
    /// </summary>
    private const double SafeZoneClockEpsilon = 10000;

    /// <summary>
    /// A pressurized seat's fill level, by up to two breaths of a 60 L seat. A seated pilot breathes
    /// OxygenConsumptionRate (0.063 L) out of the seat every 100 frames (MyCharacterOxygenComponent.UpdateOxygen),
    /// and MyCockpit.UpdateBeforeSimulation100 tops the seat back up to the air's oxygen level, so in breathable
    /// air the level saws between 1 and one breath below it, and in vacuum it falls one breath per step. Which
    /// side of the step each node froze or re-emitted is the phase of its own 100-frame updates: three cockpits
    /// came back exactly 0.063 / 60 = 0.00105 short of a full source (octahedron-1191, 2026-10-20, #1253: piloted
    /// Ion ships, 2 pairs). 0.0025 is 0.15 L of the smallest cockpit; a lost or reset level differs by the whole
    /// fill. A 1 L cryo chamber's breath is 0.063 and stays a residual: none has been seen.
    /// </summary>
    private const double SeatOxygenEpsilon = 0.0025;

    /// <summary>
    /// SE-1152: a counting-down warhead, in milliseconds. MyWarheads.UpdateBeforeSimulation takes 16 ms from every
    /// counting-down warhead each frame, and it is a session component, so the freeze does not hold it: the import
    /// re-emits the restored countdown less the frames between its OnAddedToScene and the validation (one frame on
    /// octahedron-test: 1000 against 984). 2 s is 125 frames; a lost countdown differs by the whole value.
    /// </summary>
    private const double WarheadClockEpsilon = 2000;

    /// <summary>
    /// SE-1154: a character's suit gases (OxygenLevel and each StoredGas FillLevel), by up to two breaths of the
    /// 30 L oxygen suit. In breathable air MyCharacterOxygenComponent.UpdateGassesFillLevelsAndAmounts refills the
    /// suit every 100 frames, and the character draws OxygenConsumptionRate (0.063 L) between refills, so the suit
    /// saws between full and one breath under, and which side each node captured is the phase of its own updates:
    /// five seated pilots came back at 1 against exactly 1 - 0.063 / 30 = 0.9979 (octahedron-test 2026-11-06).
    /// 0.005 is 0.15 L of oxygen; a lost or reset suit differs by far more.
    /// </summary>
    private const double SuitGasEpsilon = 0.005;

    /// <summary>
    /// SE-1247, SE-1557: a gas tank's fill ratio. A tank feeding thrusters or an engine keeps draining on the target between
    /// the import's activation and the validation, a few parts in 100 000 (0.96691 against 0.96686, octahedron-test
    /// 2026-11-15). 5e-4 is ten times the largest drift seen; a lost or reset tank differs by the whole fill.
    /// </summary>
    private const double FilledRatioEpsilon = 5e-4;

    /// <summary>
    /// SE-1557: a thruster's override is a float, and came back one float step apart (63774.547 against 63774.543,
    /// octahedron-test 2026-11-15). One part in a million covers a few steps; a changed override differs by more.
    /// </summary>
    private const double ThrustOverrideRelative = 1e-6;

    private static bool IsCharacterSuitGas(string path)
    {
        if (path.EndsWith("/FillLevel", StringComparison.Ordinal))
            return path.Contains("/StoredGases/StoredGas", StringComparison.Ordinal);
        if (!path.EndsWith("/OxygenLevel", StringComparison.Ordinal))
            return false;
        int parent = path.LastIndexOf('/', path.Length - "/OxygenLevel".Length - 1);
        return string.CompareOrdinal(path, parent + 1, "Pilot#", 0, "Pilot#".Length) == 0
            || string.CompareOrdinal(
                path,
                parent + 1,
                "MyObjectBuilder_EntityBase#",
                0,
                "MyObjectBuilder_EntityBase#".Length
            ) == 0;
    }

    private static bool IsBlockField(string path, string field)
    {
        if (path.Length < field.Length + 2 || !path.EndsWith("/" + field, StringComparison.Ordinal))
            return false;
        int parent = path.LastIndexOf('/', path.Length - field.Length - 2);
        return string.CompareOrdinal(
                path,
                parent + 1,
                "MyObjectBuilder_CubeBlock",
                0,
                "MyObjectBuilder_CubeBlock".Length
            ) == 0;
    }

    private static double EpsilonFor(string path) =>
        path.Contains("/PositionAndOrientation/Forward", StringComparison.Ordinal)
        || path.Contains("/PositionAndOrientation/Up", StringComparison.Ordinal)
        || path.Contains("/PositionAndOrientation/Orientation", StringComparison.Ordinal)
            ? OrientationEpsilon
        : path.Contains("/LinearVelocity", StringComparison.Ordinal)
        || path.Contains("/AngularVelocity", StringComparison.Ordinal)
            ? VelocityEpsilon
        : path.EndsWith("/Component/UpkeepTime", StringComparison.Ordinal)
        || path.EndsWith("/Component/ActivationTime", StringComparison.Ordinal)
            ? SafeZoneClockEpsilon
        : IsBlockField(path, "OxygenLevel") ? SeatOxygenEpsilon
        : IsBlockField(path, "CountdownMs") ? WarheadClockEpsilon
        : IsBlockField(path, "FilledRatio") ? FilledRatioEpsilon
        : IsCharacterSuitGas(path) ? SuitGasEpsilon
        : 2e-5;

    /// <summary>T-0363: the value MyFueledPowerProducer.Init restores from a saved capacity (MathHelper.Clamp to [0, max]).</summary>
    internal static float ClampCapacity(float capacity, float maximum) =>
        capacity < 0f ? 0f
        : capacity > maximum ? maximum
        : capacity;

    /// <summary>
    /// SE-1155, SE-1556: the amount MyInventory.InitItems restores from a saved stack: at most what
    /// ComputeAmountThatFits gives beside the stacks loaded before it, in the same double arithmetic over the item's
    /// float volume and mass. The load adds with simplifiedMassAndVolumeCalculation, which on a server still adds each
    /// stack's volume and mass to the running totals (AddVolumeAndMass), so <paramref name="currentVolume"/> and
    /// <paramref name="currentMass"/> are those of the stacks before this one. The slot limit of an inventory with a
    /// MaxItemCount is not modelled.
    /// </summary>
    internal static MyFixedPoint LoadedAmount(
        MyFixedPoint amount,
        MyFixedPoint maxVolume,
        MyFixedPoint maxMass,
        float volume,
        float mass,
        bool integral,
        MyFixedPoint currentVolume = default,
        MyFixedPoint currentMass = default
    )
    {
        MyFixedPoint byVolume = MyFixedPoint.Max(
            (MyFixedPoint)(
                ((double)maxVolume - Math.Max((double)currentVolume, 0.0)) * (1.0 / (double)volume)
            ),
            0
        );
        MyFixedPoint byMass = MyFixedPoint.Max(
            (MyFixedPoint)(
                ((double)maxMass - Math.Max((double)currentMass, 0.0)) * (1.0 / (double)mass)
            ),
            0
        );
        MyFixedPoint fits = MyFixedPoint.Min(byVolume, byMass);
        if (integral)
            fits = MyFixedPoint.Floor((MyFixedPoint)(Math.Round((double)fits * 1000.0) / 1000.0));
        return MyFixedPoint.Min(fits, amount);
    }

    /// <summary>
    /// SE-1556: what MyInventory.InitItems restores from the saved stacks of one inventory, in their saved order: each
    /// stack is cut to what fits beside the ones before it, so in a full inventory of several stacks it is a later
    /// stack that comes back smaller, by the rounding the live adds let through. A stack that loads as 0 is not loaded.
    /// </summary>
    internal static MyFixedPoint[] LoadedAmounts(
        IReadOnlyList<(MyFixedPoint Amount, float Volume, float Mass, bool Integral)> stacks,
        MyFixedPoint maxVolume,
        MyFixedPoint maxMass
    )
    {
        MyFixedPoint[] loaded = new MyFixedPoint[stacks.Count];
        MyFixedPoint currentVolume = 0,
            currentMass = 0;
        for (int index = 0; index < stacks.Count; index++)
        {
            (MyFixedPoint amount, float volume, float mass, bool integral) = stacks[index];
            if (amount <= 0)
                continue;
            loaded[index] = LoadedAmount(
                amount,
                maxVolume,
                maxMass,
                volume,
                mass,
                integral,
                currentVolume,
                currentMass
            );
            currentVolume += loaded[index] * volume;
            currentMass += loaded[index] * mass;
        }
        return loaded;
    }

    private static bool ValuesEqual(
        string left,
        string right,
        double absolute = 2e-5,
        double relative = 1e-9
    )
    {
        if (left == right)
            return true;
        // Whole numbers, such as ids: a relative tolerance would take two long ones that differ for the same.
        if (
            relative <= 1e-9
            && Int128.TryParse(left, CultureInfo.InvariantCulture, out Int128 m)
            && Int128.TryParse(right, CultureInfo.InvariantCulture, out Int128 n)
        )
            return Int128.Abs(m - n) <= (Int128)absolute;
        return double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out double a)
            && double.TryParse(
                right,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double b
            )
            && Math.Abs(a - b) <= Math.Max(absolute, relative * Math.Max(Math.Abs(a), Math.Abs(b)));
    }

    private static double RelativeFor(string path) =>
        IsBlockField(path, "ThrustOverride") ? ThrustOverrideRelative : 1e-9;

    // The recursive comparison, collecting residual entries instead of answering a bare bool: the
    // abort log and the P3-HND scenarios both assert on the entries themselves. Capped - a structural
    // shift (one missing child) cascades positionally, and 32 entries diagnose anything the dumps can.
    internal const int ResidualCap = 32;

    /// <summary>
    /// Every differing leaf between two builders' normalised documents, uncapped, as
    /// "path: left != right" - the delta classifier's input (HandoverDelta.md §3). Same walk,
    /// same normalisation and lazy-id stripping as the gate, so whatever the gate would call a
    /// residual is a diff here and vice versa.
    /// </summary>
    internal static List<string> DiffPaths(
        MyObjectBuilder_EntityBase left,
        MyObjectBuilder_EntityBase right
    )
    {
        XDocument a = ToDocument(new[] { left }),
            b = ToDocument(new[] { right });
        NormalizeDocument(a);
        NormalizeDocument(b);
        StripLazyBlockEntityIds(a, b);
        MatchRaisedOreDetectorRanges(a, b);
        List<string> found = new List<string>();
        Collect(a.Root, b.Root, a.Root?.Name.LocalName ?? "?", found, int.MaxValue);
        return found;
    }

    /// <summary>
    /// Self-test hook: the gate's residuals between two builder DOCUMENTS given as XML - the same
    /// normalisation and walk as Residuals, without needing live object builders. Lets a
    /// normalisation rule be pinned against the exact XML of the handover-diff dump it came from.
    /// </summary>
    internal static List<string> ResidualsOfXml(
        string leftXml,
        string rightXml,
        HashSet<long> displacedPilots = null
    )
    {
        XDocument a = XDocument.Parse(leftXml),
            b = XDocument.Parse(rightXml);
        NormalizeDocument(a);
        NormalizeDocument(b);
        if (displacedPilots != null && displacedPilots.Count > 0)
            StripDisplacedPilots(a, b, displacedPilots);
        MatchRaisedOreDetectorRanges(a, b);
        List<string> found = new List<string>();
        Collect(a.Root, b.Root, a.Root?.Name.LocalName ?? "?", found);
        return found;
    }

    private static void Collect(XElement left, XElement right, string path, List<string> found) =>
        Collect(left, right, path, found, ResidualCap);

    private static void Collect(
        XElement left,
        XElement right,
        string path,
        List<string> found,
        int Cap
    )
    {
        if (left == null || right == null)
        {
            if (left != right)
                found.Add(path + ": missing document root");
            return;
        }
        if (found.Count >= Cap)
            return;
        if (left.Name != right.Name)
        {
            found.Add(path + ": element " + left.Name.LocalName + " != " + right.Name.LocalName);
            return;
        }
        foreach (XAttribute attribute in left.Attributes())
        {
            if (found.Count >= Cap)
                return;
            XAttribute other = right.Attribute(attribute.Name);
            if (
                other == null
                || !ValuesEqual(attribute.Value, other.Value, EpsilonFor(path), RelativeFor(path))
            )
                found.Add(
                    path
                        + "/@"
                        + attribute.Name.LocalName
                        + ": "
                        + Clip(attribute.Value)
                        + " != "
                        + (other == null ? "(absent)" : Clip(other.Value))
                );
        }
        foreach (XAttribute attribute in right.Attributes())
        {
            if (found.Count >= Cap)
                return;
            if (left.Attribute(attribute.Name) == null)
                found.Add(
                    path
                        + "/@"
                        + attribute.Name.LocalName
                        + ": (absent) != "
                        + Clip(attribute.Value)
                );
        }
        if (!left.HasElements && !right.HasElements)
        {
            if (!LeafValuesEqual(left, right, path))
                found.Add(path + ": " + Clip(left.Value) + " != " + Clip(right.Value));
            return;
        }
        XElement[] leftChildren = left.Elements().ToArray(),
            rightChildren = right.Elements().ToArray();
        if (
            left.Name == "Items"
            && (
                left.Element("MyObjectBuilder_InventoryItem") != null
                || right.Element("MyObjectBuilder_InventoryItem") != null
            )
        )
        {
            if (XNode.DeepEquals(left, right))
                return;
            XElement[] leftSignificant = leftChildren
                .Where(item => !IsNegligibleStack(item))
                .ToArray();
            XElement[] rightSignificant = rightChildren
                .Where(item => !IsNegligibleStack(item))
                .ToArray();
            int firstResidual = found.Count;
            CollectChildren(leftSignificant, rightSignificant, path, found, Cap);
            // A small ore stack can also match one just above the cutoff. Try this only if dropping
            // the small stacks left a residual and the other inventory has ore near the cutoff.
            if (
                found.Count > firstResidual
                && (
                    (
                        leftSignificant.Length != leftChildren.Length
                        && rightSignificant.Any(IsOreNearCutoff)
                    )
                    || (
                        rightSignificant.Length != rightChildren.Length
                        && leftSignificant.Any(IsOreNearCutoff)
                    )
                )
                && MatchInventoryAcrossCutoff(leftChildren, rightChildren, path)
            )
                found.RemoveRange(firstResidual, found.Count - firstResidual);
            return;
        }
        CollectChildren(leftChildren, rightChildren, path, found, Cap);
    }

    private const decimal InventoryAmountCutoff = 0.01m;

    private static decimal? StackAmount(XElement item) =>
        item?.Name == "MyObjectBuilder_InventoryItem"
        && decimal.TryParse(
            item.Element("Amount")?.Value,
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out decimal amount
        )
            ? amount
            : null;

    private static bool IsNegligibleStack(XElement item) =>
        StackAmount(item) < InventoryAmountCutoff;

    private static bool IsOreStack(XElement item) =>
        item?.Name == "MyObjectBuilder_InventoryItem"
        && (string)item.Element("PhysicalContent")?.Attribute(XsiType) == "MyObjectBuilder_Ore";

    private static bool IsOreNearCutoff(XElement item) =>
        IsOreStack(item)
        && StackAmount(item) is >= InventoryAmountCutoff and < 2 * InventoryAmountCutoff;

    private static bool LeafValuesEqual(XElement left, XElement right, string path)
    {
        if (
            left.Name == "Amount"
            && (
                left.Parent?.Name == "MyObjectBuilder_InventoryItem"
                || right.Parent?.Name == "MyObjectBuilder_InventoryItem"
            )
        )
        {
            if (
                IsOreStack(left.Parent)
                && IsOreStack(right.Parent)
                && StackAmount(left.Parent) is decimal a
                && StackAmount(right.Parent) is decimal b
            )
                return a == b || (a >= 0 && b >= 0 && Math.Abs(a - b) < InventoryAmountCutoff);
            return ValuesEqual(
                NormalizeNumberText(left.Value),
                NormalizeNumberText(right.Value),
                EpsilonFor(path),
                RelativeFor(path)
            );
        }
        return ValuesEqual(left.Value, right.Value, EpsilonFor(path), RelativeFor(path));
    }

    private static bool MatchInventoryAcrossCutoff(XElement[] left, XElement[] right, string path)
    {
        // Keep the stack order. Try both ways to consume an optional stack when the next
        // significant stack could match it or a later stack of the same ore.
        var pending = new Stack<(int Left, int Right)>();
        var visited = new HashSet<(int Left, int Right)>();
        var mismatch = new List<string>();
        pending.Push((0, 0));
        while (pending.Count > 0)
        {
            (int i, int j) = pending.Pop();
            while (visited.Add((i, j)))
            {
                if (i == left.Length && j == right.Length)
                    return true;
                XElement a = i < left.Length ? left[i] : null;
                XElement b = j < right.Length ? right[j] : null;
                bool skipLeft = IsNegligibleStack(a);
                bool skipRight = IsNegligibleStack(b);
                if (skipLeft)
                    pending.Push((i + 1, j));
                if (skipRight)
                    pending.Push((i, j + 1));
                if (
                    a == null
                    || b == null
                    || (skipLeft && skipRight)
                    || ((skipLeft || skipRight) && !(IsOreStack(a) && IsOreStack(b)))
                )
                    break;
                mismatch.Clear();
                Collect(a, b, path + "/MyObjectBuilder_InventoryItem", mismatch, 1);
                if (mismatch.Count > 0)
                    break;
                i++;
                j++;
            }
        }
        return false;
    }

    private static void CollectChildren(
        XElement[] leftChildren,
        XElement[] rightChildren,
        string path,
        List<string> found,
        int Cap
    )
    {
        if (leftChildren.Length != rightChildren.Length)
            found.Add(
                path
                    + ": "
                    + leftChildren.Length
                    + " != "
                    + rightChildren.Length
                    + " child elements"
            );
        if (
            TryPairByKey(
                leftChildren,
                rightChildren,
                out (XElement Left, XElement Right)[] paired,
                out string[] onlyLeft,
                out string[] onlyRight
            )
        )
        {
            foreach (string key in onlyLeft)
            {
                if (found.Count >= Cap)
                    return;
                found.Add(
                    path
                        + "/"
                        + key.TrimEnd('#')
                        + ": present on the source side, absent on the target side"
                );
            }
            foreach (string key in onlyRight)
            {
                if (found.Count >= Cap)
                    return;
                found.Add(
                    path
                        + "/"
                        + key.TrimEnd('#')
                        + ": absent on the source side, present on the target side"
                );
            }
            foreach ((XElement a, XElement b) in paired)
            {
                if (found.Count >= Cap)
                    return;
                string key = KeyOf(a);
                Collect(
                    a,
                    b,
                    path + "/" + a.Name.LocalName + (key.Length == 0 ? "" : "#" + key),
                    found,
                    Cap
                );
            }
            return;
        }
        int shared = Math.Min(leftChildren.Length, rightChildren.Length);
        HashSet<string> repeated = RepeatedNames(leftChildren);
        for (int index = 0; index < shared && found.Count < Cap; index++)
            Collect(
                leftChildren[index],
                rightChildren[index],
                ChildPath(path, leftChildren[index], index, repeated),
                found,
                Cap
            );
    }

    /// <summary>
    /// SE-1759: the element names that occur more than once among the siblings, counted once per list. Counting
    /// them per child made the walk quadratic in a list without keys: armor blocks carry no EntityId, so a
    /// 60,000-block grid's CubeBlocks cost 3.6e9 name compares and 6.9 s of the target's import.
    /// </summary>
    private static HashSet<string> RepeatedNames(XElement[] siblings)
    {
        HashSet<string> seen = new HashSet<string>(),
            repeated = new HashSet<string>();
        foreach (XElement sibling in siblings)
            if (!seen.Add(sibling.Name.LocalName))
                repeated.Add(sibling.Name.LocalName);
        return repeated;
    }

    /// <summary>
    /// The identity of a child element, when it has one: its EntityId, or - for a component - the
    /// TypeId that says which component it is. Null when the child is genuinely positional.
    /// </summary>
    private static string KeyOf(XElement element) =>
        element.Element("EntityId")?.Value ?? element.Element("TypeId")?.Value ?? "";

    /// <summary>
    /// Pair two child lists BY IDENTITY rather than by ordinal, when every child on both sides has
    /// one and the identities are distinct within each side. Otherwise returns false and the caller
    /// keeps the positional walk, which is correct for genuinely ordered content.
    ///
    /// T-0146. NormalizeDocument already sorts ComponentData entries (see the Dictionary&lt;Type,...&gt;
    /// comment there), so this is NOT a claim that the walk is naively positional - it is a claim
    /// that the SORT KEY IS THE WRONG ONE. That key is the entry's full serialized text, so a
    /// component whose CONTENT differs between the two sides sorts to a different index, and a
    /// component absent on one side shifts every later index. The sort cures the dictionary-order
    /// disease it was written for and cannot touch either of those.
    ///
    /// Evidence that it does happen, from the node's own abort log on w31 partition 4087
    /// (2026-09-13), against two documents NormalizeDocument had already processed:
    ///
    ///     .../Pilot#72057594826576593/UsingLadderInfo: element UsingLadderInfo != EnableBroadcastingPlayerToggle
    ///
    /// An element-NAME mismatch is by definition a desynchronized walk - child i of one side is
    /// being compared with a different child i of the other - so every field after the shift is
    /// reported as a difference. That partition's block 72057594390357412 is missing a
    /// MyHierarchyComponentBase on the target side, one block of 61, which is the kind of single
    /// structural difference that produces it.
    ///
    /// A TypeId (or EntityId) key is stable under content changes and under absence, so the walk
    /// reports the missing component once, by name, instead of a disagreement about everything
    /// that follows it. How many of that partition's 20 residuals collapse is NOT claimed here -
    /// measuring it needs this walk run against genuinely normalized documents.
    ///
    /// NOTE FOR WHOEVER DEPLOYS THIS: residual PATHS change for keyed children, so
    /// <see cref="Signature"/> changes, and Orchestration.md 3.3 counts consecutive identical
    /// signatures toward HandoverBlocked. A partition mid-backoff at deploy time restarts its
    /// count. That is a one-time effect and it errs toward retrying, not toward blocking.
    /// </summary>
    private static bool TryPairByKey(
        XElement[] left,
        XElement[] right,
        out (XElement Left, XElement Right)[] paired,
        out string[] onlyLeft,
        out string[] onlyRight
    )
    {
        paired = null;
        onlyLeft = onlyRight = null;
        if (left.Length == 0 && right.Length == 0)
            return false;
        // CHEAP REJECTION FIRST. The overwhelmingly common case is two lists that already agree
        // element for element, where the positional walk is correct and keying buys nothing. Doing
        // the zip-compare BEFORE building any dictionary matters: measured on a retained w31 dump
        // pair, building first cost a median 14.73 ms against the unmodified walk's 10.66 - a 38%
        // REGRESSION on compareMs, which is game-thread time inside the frozen handover window.
        // Rejecting first brings it back. Same check, opposite order.
        if (left.Length == right.Length)
        {
            bool identical = true;
            for (int index = 0; index < left.Length; index++)
            {
                if (
                    left[index].Name == right[index].Name
                    && KeyOf(left[index]) == KeyOf(right[index])
                )
                    continue;
                identical = false;
                break;
            }
            if (identical)
                return false;
        }
        Dictionary<string, XElement> leftByKey = new Dictionary<string, XElement>(
            left.Length,
            StringComparer.Ordinal
        );
        Dictionary<string, XElement> rightByKey = new Dictionary<string, XElement>(
            right.Length,
            StringComparer.Ordinal
        );
        foreach (
            (XElement[] children, Dictionary<string, XElement> index) in new[]
            {
                (left, leftByKey),
                (right, rightByKey),
            }
        )
        {
            foreach (XElement child in children)
            {
                // The NAME is part of the key, and is enough on its own for a struct-like record
                // whose children are all distinct elements - which is what a Pilot is, and where
                // the worst cascade measured actually lives (one absent child of 30 desynchronized
                // the remaining 7). Lists of like-named children - CubeBlocks, inventory items,
                // ComponentData - collide on the name and fall back to their id or TypeId.
                // One duplicated key and the whole list stays positional: a partial key is worse
                // than none, because it silently reorders the children that have one.
                if (!index.TryAdd(child.Name.LocalName + "#" + KeyOf(child), child))
                    return false;
            }
        }
        onlyLeft = leftByKey
            .Keys.Where(key => !rightByKey.ContainsKey(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        onlyRight = rightByKey
            .Keys.Where(key => !leftByKey.ContainsKey(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        paired = left.Select(child => child.Name.LocalName + "#" + KeyOf(child))
            .Where(rightByKey.ContainsKey)
            .Select(key => (leftByKey[key], rightByKey[key]))
            .ToArray();
        return true;
    }

    // Path segments carry the child's EntityId when it has one - a dump reader finds the block by id,
    // not by ordinal - and fall back to a positional index only for repeated anonymous siblings.
    private static string ChildPath(
        string path,
        XElement child,
        int index,
        HashSet<string> repeatedNames
    )
    {
        string name = child.Name.LocalName;
        string id = child.Element("EntityId")?.Value;
        if (id != null)
            return path + "/" + name + "#" + id;
        return path + "/" + name + (repeatedNames.Contains(name) ? "[" + index + "]" : "");
    }

    private static string Clip(string value) =>
        value == null ? "(nil)"
        : value.Length <= 48 ? value
        : value.Substring(0, 48) + "…";
}

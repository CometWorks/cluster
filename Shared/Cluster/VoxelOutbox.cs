using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// Disk-backed ordered queue of voxel journal envelopes on a regular node.
/// <para>
/// The capture seam is a range-changed notification, so every queued entry describes an edit this node has
/// already applied to its own storage. An entry that dies with the process is therefore not a refused edit but a
/// local change the cluster will never see, and the owning node diverges permanently and silently. Entries are
/// written here before they count as enqueued and deleted only once the World Authority has acknowledged the
/// append, so a crash at any point either loses nothing or re-sends an entry the WA deduplicates by operation id.
/// </para>
/// <para>
/// Files are written to a sibling <c>.tmp</c> and moved into place, so a reader never sees a partial envelope;
/// the codec checksum guards the rest. Writes are not fsynced: the failure being defended against is process
/// death, which buffered-but-moved files survive, and an fsync per published range on the game thread is a
/// stutter not worth paying for host power loss.
/// </para>
/// <para>
/// SE-2445: the file <c>epochs</c> beside the entries names the Registry epoch that wrote them, one line
/// "<c>first-id epoch</c>" each time the epoch changes, so a restarted process can tell the World Authority whose
/// entries it replays. The entry files keep their names, so an older build still reads the queue. Entries below the
/// first line (written by 0.3.5x, or before the node registered) have no epoch.
/// </para>
/// </summary>
internal sealed class VoxelOutbox
{
    private const string EpochsFile = "epochs";
    private readonly string m_directory;
    private long m_lastId;
    private long m_epoch;
    private bool m_fenced;
    private readonly object m_sync = new();

    public VoxelOutbox(string directory)
    {
        m_directory = directory;
        Directory.CreateDirectory(directory);
        // A tmp file is an entry whose Add never completed, and its edit was never reported as journalled: the
        // enqueue threw, loudly. Replaying it could resurrect a half-written envelope, so clear rather than adopt.
        foreach (string stale in Directory.EnumerateFiles(directory, "*.tmp"))
            File.Delete(stale);
        m_lastId = Directory.EnumerateFiles(directory, "*.vjr").Select(Id).DefaultIfEmpty(0L).Max();
        if (m_lastId == 0)
            File.Delete(Path.Combine(directory, EpochsFile));
    }

    private static long Id(string path) =>
        long.Parse(Path.GetFileNameWithoutExtension(path), CultureInfo.InvariantCulture);

    public int Count => Directory.EnumerateFiles(m_directory, "*.vjr").Count();

    /// <summary>Persists an envelope at the tail of the queue and returns its id. Throws on any storage failure.</summary>
    public long Add(byte[] envelope, long epoch = 0)
    {
        long id;
        lock (m_sync)
        {
            if (m_fenced)
                return 0;
            id = Interlocked.Increment(ref m_lastId);
            if (epoch != m_epoch)
            {
                File.AppendAllText(
                    Path.Combine(m_directory, EpochsFile),
                    id.ToString(CultureInfo.InvariantCulture)
                        + " "
                        + epoch.ToString(CultureInfo.InvariantCulture)
                        + "\n"
                );
                m_epoch = epoch;
            }
        }
        string path = Path.Combine(
            m_directory,
            id.ToString("D20", CultureInfo.InvariantCulture) + ".vjr"
        );
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, envelope);
        File.Move(temporary, path, overwrite: true);
        return id;
    }

    /// <summary>
    /// Pending envelopes in id order, oldest first, with the epoch that wrote each (0: unknown). Ids from a previous
    /// session sort before this one's.
    /// </summary>
    public IEnumerable<(long Id, long Epoch, byte[] Envelope)> Pending()
    {
        string epochs = Path.Combine(m_directory, EpochsFile);
        (long First, long Epoch)[] changes = File.Exists(epochs)
            ?
            [
                .. File.ReadAllLines(epochs)
                    .Select(line => line.Split(' '))
                    .Where(parts => parts.Length == 2)
                    .Select(parts =>
                        (
                            long.Parse(parts[0], CultureInfo.InvariantCulture),
                            long.Parse(parts[1], CultureInfo.InvariantCulture)
                        )
                    ),
            ]
            : [];
        foreach (
            string path in Directory
                .EnumerateFiles(m_directory, "*.vjr")
                .OrderBy(value => value, StringComparer.Ordinal)
        )
        {
            long id = Id(path);
            long epoch = changes.LastOrDefault(x => x.First <= id).Epoch;
            byte[] envelope;
            try
            {
                envelope = File.ReadAllBytes(path);
            }
            catch (FileNotFoundException) when (m_fenced)
            {
                yield break;
            }
            yield return (id, epoch, envelope);
        }
    }

    /// <summary>
    /// SE-2445: the Registry fenced this node's epoch. What the outbox holds was written by a timeline the takeover
    /// rolled back (the World Authority refuses it as well); it is deleted, so a restart on this data root does not
    /// send it either, and nothing is added any more. Returns how many entries were dropped.
    /// </summary>
    public int Fence()
    {
        lock (m_sync)
        {
            m_fenced = true;
            int dropped = 0;
            foreach (string path in Directory.EnumerateFiles(m_directory, "*.vjr"))
            {
                File.Delete(path);
                dropped++;
            }
            File.Delete(Path.Combine(m_directory, EpochsFile));
            return dropped;
        }
    }

    public bool Fenced => Volatile.Read(ref m_fenced);

    /// <summary>Removes an acknowledged entry. Missing files are fine: acknowledging twice loses nothing.</summary>
    public void Acknowledge(long id) =>
        File.Delete(
            Path.Combine(m_directory, id.ToString("D20", CultureInfo.InvariantCulture) + ".vjr")
        );
}

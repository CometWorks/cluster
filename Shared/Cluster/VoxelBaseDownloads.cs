using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace ClusterPlugin;

/// <summary>World loading and background installs share the same verified file and download limit.</summary>
internal sealed class VoxelBaseDownloads
{
    internal const int Limit = 4;
    private readonly SemaphoreSlim m_slots = new(Limit);
    private readonly ConcurrentDictionary<(string Path, string Checksum), Lazy<bool>> m_pending =
        new();

    // The local path includes the storage and base version. A different checksum
    // must never join a previous install, even after a catalog rebuild.
    internal bool Install(string path, string checksum, Func<bool> install)
    {
        var key = (path, checksum);
        var pending = m_pending.GetOrAdd(
            key,
            _ => new Lazy<bool>(() =>
            {
                m_slots.Wait();
                try
                {
                    return install();
                }
                finally
                {
                    m_slots.Release();
                }
            })
        );
        try
        {
            return pending.Value;
        }
        finally
        {
            m_pending.TryRemove(KeyValuePair.Create(key, pending));
        }
    }
}

namespace ClusterRegistry;

/// <summary>A budget of plugin calls in each second: per plugin and in all.</summary>
internal sealed class PluginRateWindow(int perPlugin, int total)
{
    private readonly Dictionary<string, int> _byPlugin = new(StringComparer.Ordinal);
    private DateTimeOffset _window;
    private int _calls;

    /// <summary>Counts a call for the plugin; false over its budget or the total for this second.</summary>
    internal bool Accept(string plugin, DateTimeOffset now)
    {
        lock (_byPlugin)
        {
            if (now < _window || now - _window >= TimeSpan.FromSeconds(1))
            {
                _window = now;
                _calls = 0;
                _byPlugin.Clear();
            }
            _byPlugin.TryGetValue(plugin, out int calls);
            if (_calls >= total || calls >= perPlugin)
                return false;
            _calls++;
            _byPlugin[plugin] = calls + 1;
            return true;
        }
    }
}

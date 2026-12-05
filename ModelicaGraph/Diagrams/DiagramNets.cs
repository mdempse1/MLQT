using System.Text.RegularExpressions;
using ModelicaParser.Helpers;

namespace ModelicaGraph.Diagrams;

/// <summary>
/// Which connections are joined: connects sharing a connector are one net, transitively. A port is
/// compared without white space and without subscripts, so <c>g[1].p</c> is on <c>g.p</c>'s net,
/// and a member of a component that is itself a connector - a bus's signal, a plug's pin, one port
/// of a thermal port - is on that component's net, because a library draws the lines to them
/// running together into it.
/// </summary>
public sealed class DiagramNets
{
    private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);
    private readonly Func<string, bool>? _isConnector;

    /// <param name="connects">Every connect's two ports, the bases' counted.</param>
    /// <param name="isConnector">Whether a component of the class is itself a connector.</param>
    public DiagramNets(IEnumerable<(string PortA, string PortB)> connects, Func<string, bool>? isConnector = null)
    {
        _isConnector = isConnector;
        foreach (var (a, b) in connects)
        {
            var (ra, rb) = (Find(Key(a)), Find(Key(b)));
            if (ra != rb)
                _parent[ra] = rb;
        }
    }

    /// <summary>The net <paramref name="port"/> is on, named by one of its ports.</summary>
    public string Of(string port) => Find(Key(port));

    private string Find(string key)
    {
        while (_parent.TryGetValue(key, out var up) && up != key)
            key = up;
        return key;
    }

    private string Key(string port)
    {
        if (_isConnector is not null && ModelicaName.Segments(port).Count > 1 && _isConnector(ConnectorLocator.ComponentOf(port)))
            return ConnectorLocator.ComponentOf(port);
        return Subscripts.Replace(string.Concat(port.Where(ch => !char.IsWhiteSpace(ch))), string.Empty);
    }

    private static readonly Regex Subscripts = new(@"\[[^\]]*\]", RegexOptions.Compiled);
}

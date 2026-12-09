using ModelicaGraph.Diagrams;
using MLQT.McpServer.Dtos;
using MLQT.McpServer.Services;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Helpers;

/// <summary>
/// The layout view's <c>routeFaults</c>: <see cref="DiagramLineFaults"/>, the report the diagram line
/// check runs too (B535), as the view's DTO. The router's oracle is that report: <b>the router must
/// never draw what it calls a fault</b>.
/// </summary>
internal static class RouteFaults
{
    /// <inheritdoc cref="DiagramLineFaults.ThroughComponent"/>
    public const string ThroughComponent = DiagramLineFaults.ThroughComponent;

    /// <inheritdoc cref="DiagramLineFaults.OnAnotherLine"/>
    public const string OnAnotherLine = DiagramLineFaults.OnAnotherLine;

    /// <inheritdoc cref="DiagramLineFaults.EndOffConnector"/>
    public const string EndOffConnector = DiagramLineFaults.EndOffConnector;

    /// <inheritdoc cref="DiagramLineFaults.Diagonal"/>
    public const string Diagonal = DiagramLineFaults.Diagonal;

    /// <inheritdoc cref="DiagramLineFaults.NoLine"/>
    public const string NoLine = DiagramLineFaults.NoLine;

    /// <summary>The faults of <paramref name="classCode"/>'s own connections, in the order of its connects.</summary>
    /// <param name="session">The session, whose repositories say whether the class's repository accepts
    /// lines gathering into a bus (<c>StyleCheckingSettings.BusLinesMayGather</c>), as its check does:
    /// so a class drawn that way is not reported here, nor re-routed by a plain route_connections.
    /// Null judges by the defaults.</param>
    public static IReadOnlyList<RouteFault> Find(
        ILibraryDataService libraries, string classId, string classCode, SessionState? session = null)
        => [.. DiagramLineFaults.Find(libraries.CombinedGraph, classId, classCode,
                busLinesMayGather: BusLinesMayGather(libraries, classId, session))
            .Select(f => new RouteFault(f.PortA, f.PortB, f.Kind, f.Other, f.Detail))];

    private static bool BusLinesMayGather(ILibraryDataService libraries, string classId, SessionState? session)
        => session?.Repositories is { } repositories
           && RepositorySettings.ForClass(libraries, repositories, classId) is { BusLinesMayGather: true };
}

using Soenneker.Extensions.ValueTask;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.HttpResponseMessage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Buffers;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Soenneker.Stoplight.OpenApiBundler.Abstract;
using Soenneker.Utils.HttpClientCache.Abstract;
using Soenneker.Utils.File.Abstract;
using YamlDotNet.RepresentationModel;

namespace Soenneker.Stoplight.OpenApiBundler;

/// <inheritdoc cref="IStoplightOpenApiBundler"/>
public sealed partial class StoplightOpenApiBundler : IStoplightOpenApiBundler
{
    private const string _stoplightApiBase = "https://stoplight.io/api/v1/projects/";

    private static readonly SearchValues<char> _urlSafe = SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~/");

    [GeneratedRegex("^/api/v1/projects/(?<projectId>[^/]+)/api-docs/nodes/(?<nodePath>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StoplightNodeUrlRegex();

    private readonly HttpClient _httpClient;
    private readonly ILogger<StoplightOpenApiBundler> _logger;
    private readonly IFileUtil _fileUtil;

    private int _fetchedNodeCount;
    private int _cacheHitCount;
    private int _resolvedExternalRefCount;

    public StoplightOpenApiBundler(IHttpClientCache httpClientCache, ILogger<StoplightOpenApiBundler> logger, IFileUtil fileUtil)
    {
        _httpClient = httpClientCache.GetSync("stoplight");
        _logger = logger;
        _fileUtil = fileUtil;
    }

    public async ValueTask<string> Bundle(string projectId, string rootNodePath, string outputFilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootNodePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        string normalizedRootNodePath = NormalizeNodePath(rootNodePath);
        string fullOutputFilePath = Path.GetFullPath(outputFilePath);

        _fetchedNodeCount = 0;
        _cacheHitCount = 0;
        _resolvedExternalRefCount = 0;

        _logger.LogInformation("Starting Stoplight OpenAPI bundle for project '{ProjectId}' from '{RootNodePath}' to '{OutputFilePath}'", projectId,
            normalizedRootNodePath, fullOutputFilePath);

        var cache = new Dictionary<string, YamlNode>(StringComparer.OrdinalIgnoreCase);
        var resolutionStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        YamlNode rootNode = await GetOrParseYamlRootAsync(projectId, normalizedRootNodePath, cache, cancellationToken)
            .NoSync();
        YamlNode bundledRootNode = await ResolveExternalRefsAsync(rootNode, projectId, normalizedRootNodePath, cache, resolutionStack, cancellationToken)
            .NoSync();

        var stream = new YamlStream(new YamlDocument(bundledRootNode));
        await _fileUtil.WriteAtomically(fullOutputFilePath, async (output, ct) =>
        {
            using var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true);
            stream.Save(writer, assignAnchors: false);
            await writer.FlushAsync(ct).NoSync();
        }, log: false, cancellationToken).NoSync();

        _logger.LogInformation(
            "Completed Stoplight OpenAPI bundle to '{OutputFilePath}'. Nodes fetched: {FetchedNodeCount}, cache hits: {CacheHitCount}, external refs resolved: {ResolvedExternalRefCount}",
            fullOutputFilePath, _fetchedNodeCount, _cacheHitCount, _resolvedExternalRefCount);

        return fullOutputFilePath;
    }

    public ValueTask<string> Bundle(string stoplightNodeUrl, string outputFilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stoplightNodeUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        (string projectId, string nodePath) = ParseStoplightNodeUrl(stoplightNodeUrl);

        _logger.LogInformation("Parsed Stoplight bundle URL '{StoplightNodeUrl}' to project '{ProjectId}' and node '{NodePath}'", stoplightNodeUrl, projectId,
            nodePath);

        return Bundle(projectId, nodePath, outputFilePath, cancellationToken);
    }

    private async ValueTask<string> FetchNodeContentAsync(string projectId, string nodePath, CancellationToken cancellationToken)
    {
        string requestUri = $"{_stoplightApiBase}{Uri.EscapeDataString(projectId)}/api-docs/nodes/{EscapeNodePathForUrl(nodePath)}";

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Fetching Stoplight node '{NodePath}' from '{RequestUri}'", nodePath, requestUri);

        using HttpRequestMessage request = new(HttpMethod.Get, requestUri);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                                                              .NoSync();

        await response.EnsureSuccess(_logger, cancellationToken).NoSync();

        string payload = await response.Content.ReadAsStringAsync(cancellationToken)
                                       .NoSync();
        _fetchedNodeCount++;

        if (TryExtractEnvelopeContent(payload, out string? content) && !string.IsNullOrWhiteSpace(content))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Fetched Stoplight node '{NodePath}' via JSON envelope with {CharacterCount} characters", nodePath, content.Length);
            return content;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Fetched Stoplight node '{NodePath}' as raw payload with {CharacterCount} characters", nodePath, payload.Length);

        return payload;
    }

    private static bool TryExtractEnvelopeContent(string payload, out string? content)
    {
        content = null;

        if (!payload.AsSpan().TrimStart().StartsWith("{"))
            return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (!doc.RootElement.TryGetProperty("content", out JsonElement contentElement))
                return false;

            if (contentElement.ValueKind != JsonValueKind.String)
                return false;

            content = contentElement.GetString();
            return !string.IsNullOrWhiteSpace(content);
        }
        catch
        {
            return false;
        }
    }

    private static int CountReferences(YamlStream stream)
    {
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (YamlDocument document in stream.Documents)
            VisitYamlNode(document.RootNode, refs);
        return refs.Count;

        static void VisitYamlNode(YamlNode? node, HashSet<string> refs)
        {
            if (node is null)
                return;

            switch (node)
            {
                case YamlMappingNode mapping:
                {
                    foreach ((YamlNode keyNode, YamlNode valueNode) in mapping.Children)
                    {
                        if (keyNode is YamlScalarNode keyScalar && string.Equals(keyScalar.Value, "$ref", StringComparison.Ordinal) &&
                            valueNode is YamlScalarNode valueScalar && !string.IsNullOrWhiteSpace(valueScalar.Value))
                        {
                            refs.Add(valueScalar.Value!);
                        }
                        else
                        {
                            VisitYamlNode(valueNode, refs);
                        }
                    }

                    break;
                }
                case YamlSequenceNode sequence:
                {
                    foreach (YamlNode child in sequence.Children)
                    {
                        VisitYamlNode(child, refs);
                    }

                    break;
                }
            }
        }
    }

    private static bool IsLocalDocumentRef(string reference)
    {
        return reference.StartsWith("#/", StringComparison.Ordinal) || reference == "#";
    }

    private static bool IsRemoteAbsoluteUrl(string reference)
    {
        return Uri.TryCreate(reference, UriKind.Absolute, out _);
    }

    private static string ResolveRelativeNodePath(string currentDirectoryNodePath, string reference)
    {
        string pathPart = reference;
        int hashIndex = pathPart.IndexOf('#');

        if (hashIndex >= 0)
            pathPart = pathPart[..hashIndex];

        int queryIndex = pathPart.IndexOf('?');

        if (queryIndex >= 0)
            pathPart = pathPart[..queryIndex];

        pathPart = pathPart.Replace('\\', '/');

        if (string.IsNullOrWhiteSpace(pathPart))
            throw new InvalidOperationException($"Cannot resolve external ref '{reference}' because it does not contain a path.");

        string combined = CombinePosixPaths(currentDirectoryNodePath, pathPart);
        return NormalizeNodePath(combined);
    }

    private static string CombinePosixPaths(string leftDirectory, string rightRelativePath)
    {
        if (string.IsNullOrWhiteSpace(leftDirectory))
            return rightRelativePath;

        if (string.IsNullOrWhiteSpace(rightRelativePath))
            return leftDirectory;

        return $"{leftDirectory.TrimEnd('/')}/{rightRelativePath.TrimStart('/')}";
    }

    private static string NormalizeNodePath(string nodePath)
    {
        ReadOnlySpan<char> path = nodePath.AsSpan().Trim();
        if (path.IsEmpty)
            return string.Empty;
        if (path.Length == nodePath.Length && path[0] != '/' && path[^1] != '/' &&
            !path.Contains('\\') && !path.Contains("//", StringComparison.Ordinal) &&
            !path.StartsWith(".") && !path.Contains("/.", StringComparison.Ordinal))
            return nodePath;

        Span<char> normalized = path.Length <= 512 ? stackalloc char[path.Length] : new char[path.Length];
        int length = 0;
        foreach (Range part in path.SplitAny("/\\"))
        {
            ReadOnlySpan<char> segment = path[part];
            if (segment.IsEmpty || segment is ".")
                continue;
            if (segment is "..")
            {
                if (length == 0)
                    throw new InvalidOperationException($"Cannot normalize node path '{nodePath}' because it escapes above the project root.");
                length = Math.Max(0, normalized[..length].LastIndexOf('/'));
                continue;
            }

            if (length != 0)
                normalized[length++] = '/';
            segment.CopyTo(normalized[length..]);
            length += segment.Length;
        }

        return new string(normalized[..length]);
    }

    private static string GetDirectoryNodePath(string nodePath)
    {
        int index = nodePath.LastIndexOf('/');

        return index < 0 ? string.Empty : nodePath[..index];
    }

    private static string EscapeNodePathForUrl(string nodePath)
    {
        if (!nodePath.AsSpan().ContainsAnyExcept(_urlSafe))
            return nodePath;
        // Preserve path separators without allocating a second escaped string.
        Span<char> buffer = stackalloc char[512];
        int written = 0;
        foreach (Range range in nodePath.AsSpan().Split('/'))
        {
            if (!Uri.TryEscapeDataString(nodePath.AsSpan(range), buffer[written..], out int count))
                return Uri.EscapeDataString(nodePath).Replace("%2F", "/", StringComparison.Ordinal);

            written += count;
            if (range.End.Value < nodePath.Length)
            {
                if (written == buffer.Length)
                    return Uri.EscapeDataString(nodePath).Replace("%2F", "/", StringComparison.Ordinal);

                buffer[written++] = '/';
            }
        }

        return new string(buffer[..written]);
    }

    private async ValueTask<YamlNode> ResolveExternalRefsAsync(YamlNode node, string projectId, string currentNodePath, IDictionary<string, YamlNode> cache,
        ISet<string> resolutionStack, CancellationToken cancellationToken)
    {
        switch (node)
        {
            case YamlMappingNode mappingNode:
            {
                if (TryGetRefValue(mappingNode, out string? reference) && !string.IsNullOrWhiteSpace(reference) && !IsLocalDocumentRef(reference) &&
                    !IsRemoteAbsoluteUrl(reference))
                {
                    _resolvedExternalRefCount++;
                    string resolutionKey = $"{projectId}|{currentNodePath}|{reference}";

                    if (!resolutionStack.Add(resolutionKey))
                    {
                        _logger.LogError(
                            "Circular external reference detected while bundling project '{ProjectId}': current '{CurrentNodePath}', ref '{Reference}'",
                            projectId, currentNodePath, reference);
                        throw new InvalidOperationException($"Circular external reference detected while bundling: {reference}");
                    }

                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug("Resolving external ref '{Reference}' from node '{CurrentNodePath}'", reference, currentNodePath);

                    try
                    {
                        YamlNode resolvedRefNode =
                            await ResolveReferencedNodeAsync(reference, projectId, currentNodePath, cache, resolutionStack, cancellationToken)
                                .NoSync();

                        if (mappingNode.Children.Count == 1)
                            return resolvedRefNode;

                        if (resolvedRefNode is not YamlMappingNode resolvedMappingNode)
                            return resolvedRefNode;

                        // Resolution builds a fresh output tree, so sibling overrides are local to this reference.
                        var mergedMapping = resolvedMappingNode;
                        foreach ((YamlNode key, YamlNode value) in mappingNode.Children)
                        {
                            if (key is YamlScalarNode scalarKey && string.Equals(scalarKey.Value, "$ref", StringComparison.Ordinal))
                                continue;

                            mergedMapping.Children[CloneYamlNode(key)] =
                                await ResolveExternalRefsAsync(value, projectId, currentNodePath, cache, resolutionStack, cancellationToken)
                                    .NoSync();
                        }

                        return mergedMapping;
                    }
                    finally
                    {
                        resolutionStack.Remove(resolutionKey);
                    }
                }

                var resolvedMapping = new YamlMappingNode();

                foreach ((YamlNode key, YamlNode value) in mappingNode.Children)
                {
                    resolvedMapping.Add(CloneYamlNode(key),
                        await ResolveExternalRefsAsync(value, projectId, currentNodePath, cache, resolutionStack, cancellationToken)
                            .NoSync());
                }

                return resolvedMapping;
            }
            case YamlSequenceNode sequenceNode:
            {
                var resolvedSequence = new YamlSequenceNode();

                foreach (YamlNode child in sequenceNode.Children)
                {
                    resolvedSequence.Add(await ResolveExternalRefsAsync(child, projectId, currentNodePath, cache, resolutionStack, cancellationToken)
                        .NoSync());
                }

                return resolvedSequence;
            }
            default:
                return CloneYamlNode(node);
        }
    }

    private async ValueTask<YamlNode> ResolveReferencedNodeAsync(string reference, string projectId, string currentNodePath,
        IDictionary<string, YamlNode> cache, ISet<string> resolutionStack, CancellationToken cancellationToken)
    {
        SplitReference(reference, out string relativePath, out string? fragment);

        string referencedNodePath = ResolveRelativeNodePath(GetDirectoryNodePath(currentNodePath), relativePath);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Resolved external ref '{Reference}' from '{CurrentNodePath}' to node '{ReferencedNodePath}' with fragment '{Fragment}'", reference,
                currentNodePath, referencedNodePath, fragment ?? "<none>");
        YamlNode referencedRootNode = await GetOrParseYamlRootAsync(projectId, referencedNodePath, cache, cancellationToken)
            .NoSync();
        YamlNode targetNode = string.IsNullOrWhiteSpace(fragment) ? referencedRootNode : ResolveJsonPointer(referencedRootNode, fragment!, referencedNodePath);

        return await ResolveExternalRefsAsync(targetNode, projectId, referencedNodePath, cache, resolutionStack, cancellationToken)
            .NoSync();
    }

    private async ValueTask<YamlNode> GetOrParseYamlRootAsync(string projectId, string nodePath, IDictionary<string, YamlNode> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(nodePath, out YamlNode? cachedNode))
        {
            _cacheHitCount++;
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Using cached Stoplight node '{NodePath}'", nodePath);
            return cachedNode;
        }

        string yaml = await FetchNodeContentAsync(projectId, nodePath, cancellationToken)
            .NoSync();
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Parsing Stoplight node '{NodePath}'", nodePath);
        YamlStream stream = ParseYaml(yaml, nodePath);
        YamlNode parsedNode = stream.Documents[0].RootNode;
        // Only read from the parsed tree. ResolveExternalRefsAsync copies the selected subtree.
        cache[nodePath] = parsedNode;
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Parsed Stoplight node '{NodePath}' with {ExternalRefCount} external refs discovered", nodePath, CountReferences(stream));
        }

        return parsedNode;
    }

    private static YamlStream ParseYaml(string yaml, string filePath)
    {
        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yaml);
            stream.Load(reader);

            if (stream.Documents.Count == 0)
                throw new InvalidOperationException($"No YAML document was found in '{filePath}'.");

            return stream;
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"Failed to parse YAML file '{filePath}'.", e);
        }
    }

    private static void SplitReference(string reference, out string path, out string? fragment)
    {
        int hashIndex = reference.IndexOf('#');

        if (hashIndex < 0)
        {
            path = reference;
            fragment = null;
            return;
        }

        path = reference[..hashIndex];
        fragment = reference[hashIndex..];
    }

    private static YamlNode ResolveJsonPointer(YamlNode rootNode, string fragment, string filePath)
    {
        if (fragment == "#")
            return rootNode;

        if (!fragment.StartsWith("#/", StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported fragment '{fragment}' in '{filePath}'.");

        ReadOnlySpan<char> pointer = fragment.AsSpan(2);
        YamlNode currentNode = rootNode;

        foreach (Range range in pointer.Split('/'))
        {
            ReadOnlySpan<char> segment = pointer[range];
            if (segment.Contains('~'))
                segment = UnescapeJsonPointerSegment(segment.ToString());
            currentNode = currentNode switch
            {
                YamlMappingNode mappingNode => ResolveMappingChild(mappingNode, segment, filePath, fragment),
                YamlSequenceNode sequenceNode => ResolveSequenceChild(sequenceNode, segment, filePath, fragment),
                _ => throw new InvalidOperationException($"Unable to resolve fragment '{fragment}' in '{filePath}'.")
            };
        }

        return currentNode;
    }

    private static YamlNode ResolveMappingChild(YamlMappingNode mappingNode, ReadOnlySpan<char> segment, string filePath, string fragment)
    {
        foreach ((YamlNode keyNode, YamlNode valueNode) in mappingNode.Children)
        {
            if (keyNode is YamlScalarNode scalarNode && scalarNode.Value is { } value && segment.SequenceEqual(value))
                return valueNode;
        }

        throw new InvalidOperationException($"Fragment '{fragment}' could not be resolved in '{filePath}'.");
    }

    private static YamlNode ResolveSequenceChild(YamlSequenceNode sequenceNode, ReadOnlySpan<char> segment, string filePath, string fragment)
    {
        if (!int.TryParse(segment, out int index) || index < 0 || index >= sequenceNode.Children.Count)
            throw new InvalidOperationException($"Fragment '{fragment}' could not be resolved in '{filePath}'.");

        return sequenceNode.Children[index];
    }

    private static string UnescapeJsonPointerSegment(string segment)
    {
        return segment.Replace("~1", "/")
                      .Replace("~0", "~");
    }

    private static bool TryGetRefValue(YamlMappingNode mappingNode, out string? reference)
    {
        foreach ((YamlNode keyNode, YamlNode valueNode) in mappingNode.Children)
        {
            if (keyNode is YamlScalarNode keyScalar && string.Equals(keyScalar.Value, "$ref", StringComparison.Ordinal) &&
                valueNode is YamlScalarNode valueScalar)
            {
                reference = valueScalar.Value;
                return true;
            }
        }

        reference = null;
        return false;
    }

    private static YamlNode CloneYamlNode(YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode scalarNode:
                return new YamlScalarNode(scalarNode.Value)
                {
                    Anchor = scalarNode.Anchor,
                    Tag = scalarNode.Tag,
                    Style = scalarNode.Style
                };
            case YamlSequenceNode sequenceNode:
            {
                var clone = new YamlSequenceNode()
                {
                    Anchor = sequenceNode.Anchor,
                    Tag = sequenceNode.Tag,
                    Style = sequenceNode.Style
                };

                foreach (YamlNode child in sequenceNode.Children)
                    clone.Add(CloneYamlNode(child));
                return clone;
            }
            case YamlMappingNode mappingNode:
            {
                var clone = new YamlMappingNode
                {
                    Anchor = mappingNode.Anchor,
                    Tag = mappingNode.Tag,
                    Style = mappingNode.Style
                };

                foreach ((YamlNode keyNode, YamlNode valueNode) in mappingNode.Children)
                {
                    clone.Add(CloneYamlNode(keyNode), CloneYamlNode(valueNode));
                }

                return clone;
            }
            default:
                throw new NotSupportedException($"YAML node type '{node.GetType().Name}' is not supported.");
        }
    }

    private static (string projectId, string nodePath) ParseStoplightNodeUrl(string stoplightNodeUrl)
    {
        if (!Uri.TryCreate(stoplightNodeUrl, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"'{stoplightNodeUrl}' is not a valid absolute URL.", nameof(stoplightNodeUrl));

        Match match = StoplightNodeUrlRegex().Match(uri.AbsolutePath);

        if (!match.Success)
            throw new ArgumentException($"'{stoplightNodeUrl}' is not a supported Stoplight node URL.", nameof(stoplightNodeUrl));

        string projectId = Uri.UnescapeDataString(match.Groups["projectId"].ValueSpan);
        string nodePath = Uri.UnescapeDataString(match.Groups["nodePath"].ValueSpan);

        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(nodePath))
            throw new ArgumentException($"'{stoplightNodeUrl}' is missing the project id or node path.", nameof(stoplightNodeUrl));

        return (projectId, nodePath);
    }
}

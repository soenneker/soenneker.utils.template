using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Scriban;
using Scriban.Runtime;
using Scriban.Syntax;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Template.Abstract;

namespace Soenneker.Utils.Template;

public sealed class TemplateUtil : ITemplateUtil
{
    private const int _maxRetainedChars = 32 * 1024;

    [ThreadStatic]
    private static TemplateContext? _idleContext;

    private readonly IFileUtil _fileUtil;
    private readonly ILogger<TemplateUtil> _logger;
    private readonly ConcurrentDictionary<string, CachedTemplate> _templateCache = new(StringComparer.Ordinal);

    public TemplateUtil(IFileUtil fileUtil, ILogger<TemplateUtil> logger)
    {
        _fileUtil = fileUtil;
        _logger = logger;
    }

    public async ValueTask<string> Render(string templateFilePath, Dictionary<string, object> tokens,
        Dictionary<string, string>? partials = null, CancellationToken cancellationToken = default)
    {
        if (templateFilePath.IsNullOrWhiteSpace())
            throw new ArgumentException("Template file path is required", nameof(templateFilePath));

        try
        {
            CachedTemplate parsedTemplate =
                await GetTemplate(templateFilePath, "Template", cancellationToken).NoSync();

            if (parsedTemplate.Literal is { } literal && tokens is not null && !cancellationToken.IsCancellationRequested)
                return literal;

            ScriptObject globals = BuildGlobals(tokens!, partials, out bool reusable);
            return await RenderParsed(parsedTemplate, globals, reusable, cancellationToken).NoSync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render template: {TemplateFilePath}", templateFilePath);
            throw;
        }
    }

    public async ValueTask<string> RenderWithContent(string templateFilePath, Dictionary<string, object> tokens,
        string contentFilePath, string contentPlaceholderKey = "Body", Dictionary<string, string>? partials = null,
        CancellationToken cancellationToken = default)
    {
        if (contentFilePath.IsNullOrWhiteSpace())
            throw new ArgumentException("Content file path is required", nameof(contentFilePath));

        // Build globals once (tokens + partials), then render content into a string,
        // then render the main template with an augmented globals object (no mutation of tokens).
        ScriptObject baseGlobals = BuildGlobals(tokens, partials, out bool reusable, extraCapacity: 1);
        int initialCount = baseGlobals.Count;

        CachedTemplate contentTemplate =
            await GetTemplate(contentFilePath, "Content template", cancellationToken).NoSync();

        string renderedContent = await RenderParsed(contentTemplate, baseGlobals, reusable, cancellationToken).NoSync();

        ScriptObject finalGlobals = baseGlobals;
        if (baseGlobals.Count != initialCount)
        {
            reusable = false;
            finalGlobals = new ScriptObject(baseGlobals.Count + 1);
            foreach (KeyValuePair<string, object?> token in baseGlobals)
                finalGlobals.SetValue(token.Key, token.Value, readOnly: true);
        }

        finalGlobals.SetValue(contentPlaceholderKey, renderedContent, readOnly: true);

        // Render the main template
        return await RenderWithGlobals(templateFilePath, finalGlobals, reusable, cancellationToken).NoSync();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ScriptObject BuildGlobals(Dictionary<string, object> tokens, Dictionary<string, string>? partials, out bool reusable, int extraCapacity = 0)
    {
        int capacity = tokens.Count + (partials?.Count ?? 0) + extraCapacity;
        var scriptObject = new ScriptObject(capacity);

        // Objects and callbacks supplied by the host can retain or customize a context.
        reusable = true;
        foreach (KeyValuePair<string, object> kvp in tokens)
        {
            if (kvp.Value is not (null or string or int or bool or long or decimal or double))
                reusable = false;

            scriptObject.SetValue(kvp.Key, kvp.Value, readOnly: true);
        }

        if (partials is { Count: > 0 })
        {
            foreach (KeyValuePair<string, string> kvp in partials)
            {
                // Avoid closure allocation: store raw string
                scriptObject.SetValue(kvp.Key, kvp.Value, readOnly: true);
            }
        }

        return scriptObject;
    }

    private async ValueTask<string> RenderWithGlobals(string templateFilePath, ScriptObject globals, bool reusable,
        CancellationToken cancellationToken)
    {
        try
        {
            CachedTemplate parsedTemplate =
                await GetTemplate(templateFilePath, "Template", cancellationToken).NoSync();

            return await RenderParsed(parsedTemplate, globals, reusable, cancellationToken).NoSync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render template: {TemplateFilePath}", templateFilePath);
            throw;
        }
    }

    private static async ValueTask<string> RenderParsed(CachedTemplate template, ScriptObject globals, bool reusable, CancellationToken cancellationToken)
    {
        if (template.Literal is { } literal && !cancellationToken.IsCancellationRequested)
            return literal;

        if (reusable && !cancellationToken.IsCancellationRequested && TryRenderStrings(template.Template, globals) is { } resultText)
            return resultText;

        // Take the context out of circulation during rendering, including reentrant calls.
        int thread = Environment.CurrentManagedThreadId;
        TemplateContext context = reusable && _idleContext is not null ? _idleContext : new TemplateContext();
        if (reusable)
            _idleContext = null;

        context.CancellationToken = cancellationToken;
        int initialCount = globals.Count;
        context.PushGlobal(globals);
        string result = await template.Template.RenderAsync(context).NoSync();

        // Scriban supports resetting on the original thread. Discard failed and oversized renders.
        if (reusable && thread == Environment.CurrentManagedThreadId && globals.Count == initialCount &&
            context.Output is StringBuilderOutput output && output.Builder.Capacity <= _maxRetainedChars)
        {
            context.Reset();
            context.CancellationToken = default;
            _idleContext = context;
        }

        return result;
    }

    // Only literal text and simple global string substitutions can bypass the interpreter.
    // Leave indentation, missing variables, builtins and all executable expressions to Scriban.
    private static string? TryRenderStrings(Scriban.Template template, ScriptObject globals)
    {
        var statements = template.Page?.Body?.Statements;
        if (statements is null || statements.Count < 3)
            return null;

        int length = 0;
        for (int i = 0; i < statements.Count; i++)
        {
            switch (statements[i])
            {
                case ScriptRawStatement raw:
                    length = checked(length + raw.Text.Length);
                    break;
                case ScriptEscapeStatement { IsEntering: true, EscapeCount: 0 } when
                    i + 2 < statements.Count &&
                    statements[i + 1] is ScriptExpressionStatement { Expression: ScriptVariableGlobal variable } &&
                    statements[i + 2] is ScriptEscapeStatement { IsClosing: true, EscapeCount: 0 }:
                    if (globals[variable.Name] is not string value || value.AsSpan().ContainsAny('\r', '\n'))
                        return null;

                    if (statements.Count == 3)
                        return value;

                    length = checked(length + value.Length);
                    i += 2;
                    break;
                default:
                    return null;
            }
        }

        return string.Create(length, (statements, globals), static (destination, state) =>
        {
            for (int i = 0; i < state.statements.Count; i++)
            {
                ReadOnlySpan<char> text;
                if (state.statements[i] is ScriptRawStatement raw)
                    text = raw.Text.FullText.AsSpan(raw.Text.Index, raw.Text.Length);
                else
                {
                    var expression = (ScriptExpressionStatement)state.statements[i + 1];
                    var variable = (ScriptVariableGlobal)expression.Expression!;
                    text = ((string)state.globals[variable.Name]!).AsSpan();
                    i += 2;
                }

                text.CopyTo(destination);
                destination = destination[text.Length..];
            }
        });
    }

    private async ValueTask<CachedTemplate> GetTemplate(string path, string description,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? lastModified = await _fileUtil.GetLastModified(path, cancellationToken).NoSync();
        if (lastModified is null)
            throw new FileNotFoundException($"{description} file not found: {path}");

        string cacheKey = Path.GetFullPath(path);
        if (_templateCache.TryGetValue(cacheKey, out CachedTemplate cached) &&
            cached.LastModified == lastModified.Value)
            return cached;

        string text = await _fileUtil.Read(path, true, cancellationToken).NoSync();
        Scriban.Template parsed = Scriban.Template.Parse(text);
        if (parsed.HasErrors)
            throw new InvalidOperationException($"{description} parse errors: {string.Join(", ", parsed.Messages)}");

        string? literal = !text.Contains('{') || parsed.Page?.Body?.Statements is [ScriptRawStatement raw] && raw.Text.ToString() == text
            ? text
            : null;
        cached = new CachedTemplate(lastModified.Value, parsed, literal);
        _templateCache[cacheKey] = cached;
        return cached;
    }
}
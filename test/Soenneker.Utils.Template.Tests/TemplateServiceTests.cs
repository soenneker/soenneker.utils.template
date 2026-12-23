using Soenneker.Utils.File.Abstract;
using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;
using Soenneker.Utils.Template.Abstract;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.Template.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class TemplateUtilTests : HostedUnitTest
{
    private readonly ITemplateUtil _util;

    public TemplateUtilTests(Host host) : base(host)
    {
        _util = Resolve<ITemplateUtil>(true);
    }

    [Test]
    public async ValueTask String_substitutions_follow_scriban_whitespace_and_fallback_rules(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            const string source = "Hello {{ Name }}! {{- Extra -}} \n  {{ Name }}{{ Name }}";
            await Resolve<IFileUtil>(true).Write(path, source, cancellationToken: cancellationToken);
            Scriban.Template parsed = Scriban.Template.Parse(source);
            foreach (object name in new object[] { "Ada", "", "a\nb", 42, "{{ untouched }}" })
            {
                var tokens = new Dictionary<string, object> { ["Name"] = name };
                var partials = new Dictionary<string, string> { ["Extra"] = "x" };
                var globals = new Scriban.Runtime.ScriptObject();
                globals.SetValue("Name", name, true);
                globals.SetValue("Extra", "x", true);
                var context = new Scriban.TemplateContext();
                context.PushGlobal(globals);
                string expected = await parsed.RenderAsync(context);
                (await _util.Render(path, tokens, partials, cancellationToken)).Should().Be(expected);
            }
        }
        finally
        {
            await Resolve<IFileUtil>(true).Delete(path);
        }
    }

    [Test]
    public async ValueTask Repeated_renders_isolate_globals_and_builtin_state(CancellationToken cancellationToken)
    {
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            string first = System.IO.Path.Combine(dir, "first");
            string second = System.IO.Path.Combine(dir, "second");
            string literal = System.IO.Path.Combine(dir, "literal");
            await Resolve<IFileUtil>(true).Write(first, "{{ date.format = '%Y'; Name }}", cancellationToken: cancellationToken);
            await Resolve<IFileUtil>(true).Write(second, "{{ date.format }}|{{ Name }}", cancellationToken: cancellationToken);
            await Resolve<IFileUtil>(true).Write(literal, "p { color: red; }", cancellationToken: cancellationToken);

            string baseline = await _util.Render(second, new(), cancellationToken: cancellationToken);
            (await _util.Render(first, new() { ["Name"] = "Ada" }, cancellationToken: cancellationToken)).Should().Be("Ada");
            (await _util.Render(second, new(), cancellationToken: cancellationToken)).Should().Be(baseline);
            (await _util.Render(literal, new() { ["Name"] = "unused" }, new() { ["Name"] = "partial" }, cancellationToken))
                .Should().Be("p { color: red; }");
        }
        finally
        {
            System.IO.Directory.Delete(dir, true);
        }
    }

    [Test]
    public async ValueTask Concurrent_renders_keep_each_callers_values(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            await Resolve<IFileUtil>(true).Write(path, "{{ Name }}", cancellationToken: cancellationToken);
            await Parallel.ForAsync(0, 100, cancellationToken, async (i, ct) =>
            {
                string name = $"value-{i}";
                string result = await _util.Render(path, new() { ["Name"] = name }, cancellationToken: ct);
                result.Should().Be(name);
            });
        }
        finally
        {
            await Resolve<IFileUtil>(true).Delete(path);
        }
    }

    [Test]
    public async ValueTask Template_should_render(CancellationToken cancellationToken)
    {
        string basePath = AppContext.BaseDirectory;
        string contentPath = System.IO.Path.Combine(basePath, "content.html");
        string templatePath = System.IO.Path.Combine(basePath, "default.html");

        var tokens = new Dictionary<string, object>
        {
            {"Body", "<p>This is the HTML body content.</p>"},
            {"Message", "Hello from the template!"},
            {"Uri", "https://example.com"}
        };

        string result = await _util.RenderWithContent(templatePath, tokens, contentPath, cancellationToken: cancellationToken);

        result.Should().Contain("https://example.com");
        tokens["Body"].Should().Be("<p>This is the HTML body content.</p>");
        tokens.Count.Should().Be(3);
    }

    [Test]
    public async ValueTask Literal_cache_observes_file_changes(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            await Resolve<IFileUtil>(true).Write(path, "Hello", cancellationToken: cancellationToken);
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            (await _util.Render(path, new(), cancellationToken: cancellationToken)).Should().Be("Hello");
            await Resolve<IFileUtil>(true).Write(path, "{{ 2 + 3 }}", cancellationToken: cancellationToken);
            (await _util.Render(path, new(), cancellationToken: cancellationToken)).Should().Be("5");
        }
        finally
        {
            await Resolve<IFileUtil>(true).Delete(path);
        }
    }
}

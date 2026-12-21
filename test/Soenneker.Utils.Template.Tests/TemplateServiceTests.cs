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
    public void Default()
    {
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
            await System.IO.File.WriteAllTextAsync(path, "Hello", cancellationToken);
            System.IO.File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            (await _util.Render(path, new(), cancellationToken: cancellationToken)).Should().Be("Hello");
            await System.IO.File.WriteAllTextAsync(path, "{{ 2 + 3 }}", cancellationToken);
            (await _util.Render(path, new(), cancellationToken: cancellationToken)).Should().Be("5");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}

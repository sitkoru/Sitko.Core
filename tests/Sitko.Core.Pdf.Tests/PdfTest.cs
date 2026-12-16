using System.Text;
using Awazira.Pdf;
using Awazira.Pdf.Document;
using Awazira.Pdf.Extract;
using Awazira.Pdf.Objects;
using Xunit;

namespace Sitko.Core.Pdf.Tests;

public class PdfTest : BasePdfTest
{
    public PdfTest(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HtmlAndUrlContainRussianTextAndImage(bool fromUrl)
    {
        var scope = await GetScopeAsync();
        var renderer = scope.GetService<IPdfRenderer>();
        await using var server = await LocalPageServer.StartAsync();
        var bytes = fromUrl
            ? await renderer.GetPdfByUrlAsync(server.Url)
            : await renderer.GetPdfByHtmlAsync(server.Html);
        using var pdf = PdfDocument.Open(bytes);
        var page = new PdfExtractor(pdf.File).GetPage(0);
        Assert.Contains("Проверка русского текста", page.GetText());
        Assert.Contains("0 1 0 rg", Encoding.ASCII.GetString(GetContentBytes(pdf.Pages[0])));
        Assert.Contains(page.Images, image => !image.IsInline);
    }

    [Fact]
    public async Task PdfHonorsPageSize()
    {
        var scope = await GetScopeAsync();
        var renderer = scope.GetService<IPdfRenderer>();
        var bytes = await renderer.GetPdfByHtmlAsync("<p>Размер страницы</p>",
            new() { Width = "400px", Height = "600px" });
        using var pdf = PdfDocument.Open(bytes);
        Assert.Equal(300, pdf.Pages[0].Width, 1);
        Assert.Equal(450, pdf.Pages[0].Height, 1);
    }

    [Fact]
    public async Task CanRenderAgainAfterCleanupAndFailure()
    {
        var scope = await GetScopeAsync();
        var renderer = scope.GetService<IPdfRenderer>();
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.GetPdfByUrlAsync("invalid-url"));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var bytes = await renderer.GetPdfByHtmlAsync("<p>Повторная генерация</p>");
            using var file = PdfFile.Open(bytes);
            Assert.Contains("Повторная генерация", new PdfExtractor(file).GetPage(0).GetText());
        }
    }

    private static byte[] GetContentBytes(PdfPage page)
    {
        var contents = PdfName.Of("Contents");
        var content = new MemoryStream();
        if (page.Dictionary.GetStream(contents) is { } stream)
        {
            content.Write(stream.ReadDecoded());
        }
        else if (page.Dictionary.GetArray(contents) is { } streams)
        {
            for (var i = 0; i < streams.Count; i++)
            {
                if (streams.Get(i) is PdfStream part)
                {
                    content.Write(part.ReadDecoded());
                    content.WriteByte((byte)'\n');
                }
            }
        }

        return content.ToArray();
    }
}

using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lensee.Tests;

public sealed class OperationLineOrderingTests
{
    [Fact]
    public async Task SortsProductColorThenSignedPowerOrNumericSizeWithoutChangingLines()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var catalog = new CatalogDbContext(options);
        var lensId = Guid.NewGuid();
        var solutionId = Guid.NewGuid();
        OperationLine Line(string name, Guid productId, string type, string? color, string? sign, decimal? power, string? size) => new()
        {
            Id = Guid.NewGuid(),
            SkuId = Guid.NewGuid(),
            ProductNameSnapshot = name,
            SkuCodeSnapshot = Guid.NewGuid().ToString(),
            ProductIdSnapshot = productId,
            ProductTypeSnapshot = type,
            ColorNameSnapshot = color,
            PowerSignSnapshot = sign,
            PowerValueSnapshot = power,
            SizeSnapshot = size,
            Section = "Standard",
            EntryMode = "Packs"
        };
        var plus = Line("Lens", lensId, "Lens", "Blue", "+", 2m, null);
        var minus = Line("Lens", lensId, "Lens", "Blue", "-", 10m, null);
        var amber = Line("Lens", lensId, "Lens", "Amber", "+", 1m, null);
        var large = Line("Solution", solutionId, "Solution", null, null, null, "1L");
        var small = Line("Solution", solutionId, "Solution", null, null, null, "500ml");
        var input = new[] { plus, large, minus, small, amber };

        var sorted = await OperationLineOrdering.SortAsync(input, catalog, CancellationToken.None);

        Assert.Equal(new[] { amber.Id, minus.Id, plus.Id, small.Id, large.Id }, sorted.Select(line => line.Id));
        Assert.Equal(input.Length, sorted.Count);
    }

    [Fact]
    public async Task LegacyLinesUseCatalogValuesAndSameProductNamesStayTogether()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var catalog = new CatalogDbContext(options);
        var productId = Guid.NewGuid();
        var product = new Product { Id = productId, Name = "Lens", ProductType = "Lens" };
        var lowSku = new Sku { Id = Guid.NewGuid(), ProductId = productId, Product = product, SkuCode = "LOW", ColorName = "Blue", PowerSign = "-", PowerValue = 3m };
        var highSku = new Sku { Id = Guid.NewGuid(), ProductId = productId, Product = product, SkuCode = "HIGH", ColorName = "Blue", PowerSign = "+", PowerValue = 2m };
        catalog.Skus.AddRange(lowSku, highSku);
        await catalog.SaveChangesAsync();
        var high = new OperationLine { Id = Guid.NewGuid(), SkuId = highSku.Id, ProductNameSnapshot = "Old Lens", SkuCodeSnapshot = highSku.SkuCode, Section = "Standard", EntryMode = "Packs" };
        var low = new OperationLine { Id = Guid.NewGuid(), SkuId = lowSku.Id, ProductNameSnapshot = "Lens", SkuCodeSnapshot = lowSku.SkuCode, Section = "Standard", EntryMode = "Packs" };

        var sorted = await OperationLineOrdering.SortAsync([high, low], catalog, CancellationToken.None);

        Assert.Equal(new[] { low.Id, high.Id }, sorted.Select(line => line.Id));
    }
}

using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Catalog.Services;
using Xunit;

namespace Lensee.Tests;

public sealed class SkuCodeGeneratorTests
{
    [Theory]
    [InlineData("Clear Vision", "+", 1.25, "Galaxy Gray", "Box 3", 3, "CV-GALAXYGRAY-(+1.25)-BOX3")]
    [InlineData("Pretty Eyes", "-", 10.25, "Hazel", "Vial 1", 1, "PE-HAZEL-(-10.25)-VIAL1")]
    [InlineData("Orion", null, 0, "Very Long Color Name", "Pack 2", 2, "ORION-VERYLONGCOLORNAME-(0.00)-PACK2")]
    [InlineData("Orion", "+", 0, "Blue", "Box 3", 3, "ORION-BLUE-(0.00)-BOX3")]
    [InlineData("Clear Vision", "+", 1.25, "Plain", "Box 3", 3, "CV-BT-(+1.25)-BOX3")]
    public void Generate_LensUsesCanonicalCode(string brand, string? sign, decimal power, string color, string size, int pieces, string expected)
    {
        var product = new Product { ProductType = CatalogValidation.Lens, PiecesPerPack = pieces, Brand = new Brand { Name = brand }, Category = new Category { Name = "Colored Medical" } };
        Assert.Equal(expected, new SkuCodeGenerator().Generate(product, new SkuCodeInput(sign, power, color, size)));
    }

    [Fact]
    public void Generate_SolutionRemainsUnchanged()
    {
        var product = new Product { ProductType = CatalogValidation.Solution, Brand = new Brand { Name = "Orion" }, Category = new Category { Name = "Preservation / Conservative Solution" } };
        Assert.Equal("ORI-PCS-120ML", new SkuCodeGenerator().Generate(product, new SkuCodeInput(null, null, null, "120ml")));
    }

    [Fact]
    public void ValidateLensRequiresPowerSignAndPackage()
    {
        var missing = CatalogValidation.ValidateSku(new SkuValidationInput(null, null, "Blue", null), CatalogValidation.Lens);
        Assert.Contains("PowerValue", missing.Keys);
        Assert.Contains("Size", missing.Keys);
        Assert.Contains("PowerSign", CatalogValidation.ValidateSku(new SkuValidationInput(null, 1m, "Blue", "Box 3"), CatalogValidation.Lens).Keys);
        Assert.Empty(CatalogValidation.ValidateSku(new SkuValidationInput(null, 0m, "Blue", "Box 3"), CatalogValidation.Lens));
        var mismatch = new Dictionary<string, string[]>();
        CatalogValidation.ValidateLensPackage(mismatch, CatalogValidation.Lens, "Box 3", 2);
        Assert.Contains("Size", mismatch.Keys);
    }
}

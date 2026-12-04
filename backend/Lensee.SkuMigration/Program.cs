using System.Text.Json;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Catalog.Services;
using Microsoft.EntityFrameworkCore;

var connection = Environment.GetEnvironmentVariable("LENSEE_SKU_MIGRATION_CONNECTION");
if (string.IsNullOrWhiteSpace(connection) || args.Length == 0 ||
    !(args is ["--dry-run"] || args is ["--apply", _] || args is ["--rollback", _] || args is ["--dry-run-category-free"] || args is ["--apply-category-free", _]))
{
    Console.Error.WriteLine("Set LENSEE_SKU_MIGRATION_CONNECTION; use --dry-run, --apply MANIFEST, or --rollback MANIFEST.");
    return 2;
}
var options = new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(connection).Options;
await using var db = new CatalogDbContext(options);
await using var transaction = await db.Database.BeginTransactionAsync();
await db.Database.ExecuteSqlRawAsync("LOCK TABLE catalog.skus, catalog.products, catalog.brands, catalog.categories IN SHARE ROW EXCLUSIVE MODE");
var skus = await db.Skus.Include(s => s.Product).ThenInclude(p => p.Brand)
    .Include(s => s.Product).ThenInclude(p => p.Category).ToListAsync();
var database = db.Database.GetDbConnection().Database;
var errors = new List<string>();
var proposed = new Dictionary<Guid, string>();
var current = skus.ToDictionary(s => s.Id);
List<Change> changes;
if (args[0] == "--rollback")
{
    var manifest = JsonSerializer.Deserialize<Manifest>(await File.ReadAllTextAsync(args[1]))
        ?? throw new InvalidOperationException("Invalid manifest; nothing changed.");
    if (manifest.Version is not (1 or 2) || manifest.Database != database || manifest.Changes is null)
        throw new InvalidOperationException("Manifest version or database does not match; nothing changed.");
    changes = manifest.Changes;
    if (changes.Select(x => x.Id).Distinct().Count() != changes.Count)
        errors.Add("Manifest contains duplicate SKU IDs.");
    foreach (var change in changes)
    {
        if (change.Id == Guid.Empty || string.IsNullOrWhiteSpace(change.OldCode) || string.IsNullOrWhiteSpace(change.NewCode) || change.OldCode.Length > 100 || change.NewCode.Length > 100)
            errors.Add($"SKU {change.Id}: invalid manifest entry.");
        else if (!current.TryGetValue(change.Id, out var sku)) errors.Add($"SKU {change.Id}: missing.");
        else if (sku.SkuCode != change.NewCode) errors.Add($"SKU {change.Id}: current code does not match manifest new code.");
        else if (change.ColorChanged && sku.ColorName != change.NewColorName) errors.Add($"SKU {change.Id}: current color does not match manifest new color.");
    }
    foreach (var sku in skus) proposed[sku.Id] = sku.SkuCode;
    foreach (var change in changes.Where(c => current.ContainsKey(c.Id))) proposed[change.Id] = change.OldCode;
}
else
{
    var categoryFree = args[0].Contains("category-free", StringComparison.Ordinal);
    var generator = new SkuCodeGenerator();
    foreach (var sku in skus)
    {
        if (!CatalogValidation.IsLensProduct(sku.Product.ProductType)) { proposed.Add(sku.Id, sku.SkuCode); continue; }
        var validation = CatalogValidation.ValidateSku(new(sku.PowerSign, sku.PowerValue, sku.ColorName, sku.Size), sku.Product.ProductType);
        CatalogValidation.ValidateLensPackage(validation, sku.Product.ProductType, sku.Size, sku.Product.PiecesPerPack);
        if (validation.Count != 0)
        {
            errors.Add($"SKU {sku.Id}: {string.Join("; ", validation.SelectMany(x => x.Value))}");
            continue;
        }
        var normalizedColorName = IsTransparentLens(sku.Product) &&
            string.Equals(sku.ColorName?.Trim(), "Plain", StringComparison.OrdinalIgnoreCase)
                ? "Blue Tint"
                : sku.ColorName;
        var code = generator.Generate(sku.Product, new(sku.PowerSign, sku.PowerValue, normalizedColorName, sku.Size));
        if (sku.Product.ProductType == CatalogValidation.Lens && string.Equals(normalizedColorName?.Trim(), "Blue Tint", StringComparison.OrdinalIgnoreCase))
            code = code.Replace("-PLAIN-", "-BT-", StringComparison.Ordinal);
        if (code.Length > 100) errors.Add($"SKU {sku.Id}: generated code exceeds 100 characters.");
        proposed.Add(sku.Id, code);
    }
    changes = skus.Where(s => proposed.TryGetValue(s.Id, out var code) &&
            (s.SkuCode != code || s.ColorName != (IsTransparentLens(s.Product) &&
                string.Equals(s.ColorName?.Trim(), "Plain", StringComparison.OrdinalIgnoreCase) ? "Blue Tint" : s.ColorName)))
        .Select(s =>
        {
            var newColorName = IsTransparentLens(s.Product) &&
                string.Equals(s.ColorName?.Trim(), "Plain", StringComparison.OrdinalIgnoreCase)
                    ? "Blue Tint"
                    : s.ColorName;
            return new Change(s.Id, s.SkuCode, proposed[s.Id], s.ColorName != newColorName, s.ColorName, newColorName);
        }).ToList();
}
foreach (var collision in proposed.GroupBy(x => x.Value.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
    errors.Add($"Collision '{collision.Key}': {string.Join(", ", collision.Select(x => x.Key))}");
foreach (var change in changes)
{
    Console.WriteLine(args[0] == "--rollback" ? $"{change.Id}: {change.NewCode} -> {change.OldCode}" : $"{change.Id}: {change.OldCode} -> {change.NewCode}");
    if (change.ColorChanged) Console.WriteLine($"  color: {change.OldColorName ?? "<null>"} -> {change.NewColorName ?? "<null>"}");
}
foreach (var error in errors) Console.Error.WriteLine(error);
Console.WriteLine($"Examined {skus.Count} SKUs; {changes.Count} changes; {errors.Count} preflight errors.");
if (errors.Count != 0) return 1;
if (args[0].StartsWith("--dry-run", StringComparison.Ordinal)) { Console.WriteLine("Dry run only; no changes committed."); return 0; }
if (args[0].StartsWith("--apply", StringComparison.Ordinal))
{
    // CreateNew prevents overwriting an earlier rollback record. Flush to disk before any database update.
    var bytes = JsonSerializer.SerializeToUtf8Bytes(new Manifest(2, database, changes), new JsonSerializerOptions { WriteIndented = true });
    using var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    file.Write(bytes);
    file.Flush(flushToDisk: true);
}
var existing = skus.Select(s => s.SkuCode.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
foreach (var change in changes)
{
    var temporary = $"MIGRATION-{Guid.NewGuid():N}";
    if (existing.Contains(temporary) || proposed.Values.Contains(temporary, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("Temporary code collision; no changes committed.");
    existing.Add(temporary);
    current[change.Id].SkuCode = temporary;
    if (change.ColorChanged)
        current[change.Id].ColorName = args[0] == "--rollback" ? change.OldColorName : change.NewColorName;
}
await db.SaveChangesAsync();
foreach (var change in changes) current[change.Id].SkuCode = proposed[change.Id];
await db.SaveChangesAsync();
await transaction.CommitAsync();
Console.WriteLine(args[0] == "--rollback" ? "Rollback committed." : "Migration committed; retain the manifest for rollback.");
return 0;

static bool IsTransparentLens(Product product) =>
    product.ProductType == CatalogValidation.Lens &&
    (product.Name.Contains("Transparent", StringComparison.OrdinalIgnoreCase) ||
     product.Category.Name.Contains("Transparent", StringComparison.OrdinalIgnoreCase));

record Change(Guid Id, string OldCode, string NewCode, bool ColorChanged = false, string? OldColorName = null, string? NewColorName = null);
record Manifest(int Version, string Database, List<Change> Changes);

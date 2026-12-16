using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Application.Common.Imports;
using CloudRestaurent.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Brand = CloudRestaurent.Modules.Catalog.Domain.Brand;
using Category = CloudRestaurent.Modules.Catalog.Domain.Category;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductBarcode = CloudRestaurent.Modules.Catalog.Domain.ProductBarcode;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Catalog.Application.Imports;

/// <summary>
/// Bulk-import products from CSV.
/// Expected header (case-insensitive):
/// Name,Category,Unit,SalePrice,SKU,Brand,CostPrice,Barcode,TrackStock,Description
/// The first four are required. Unit is looked up by code and must exist. Category and
/// Brand are looked up by name; unknown ones are an error unless CreateMissing is set,
/// so a typo doesn't quietly add a category to the menu.
/// SalePrice must be a non-negative decimal. Currency is PKR.
/// </summary>
public sealed record ImportProductsCommand(string CsvContent, bool CreateMissing = false)
    : IRequest<ImportResultDto>;

public sealed class ImportProductsValidator : AbstractValidator<ImportProductsCommand>
{
    public ImportProductsValidator()
    {
        RuleFor(x => x.CsvContent).NotEmpty().WithMessage("CSV content is required.");
    }
}

public sealed class ImportProductsHandler(IAppDbContext db, ITenantContext tenantContext)
    : IRequestHandler<ImportProductsCommand, ImportResultDto>
{
    private static readonly string[] RequiredColumns = ["Name", "Category", "Unit", "SalePrice"];

    public async Task<ImportResultDto> Handle(ImportProductsCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var rows = CsvParser.Parse(request.CsvContent);
        if (rows.Count < 2)
            return new ImportResultDto(0, 0, 0,
                [new ImportRowError(0, "header", "CSV must include a header row and at least one data row.")]);

        var header = rows[0].Select(h => h.Trim()).ToList();
        // First one wins if a column is repeated (Excel also leaves empty trailing columns).
        var headerIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Count; i++) headerIdx.TryAdd(header[i], i);

        var missing = RequiredColumns.Where(c => !headerIdx.ContainsKey(c)).ToList();
        if (missing.Count > 0)
            return new ImportResultDto(rows.Count - 1, 0, rows.Count - 1,
                [new ImportRowError(0, "header", $"Missing required columns: {string.Join(", ", missing)}")]);

        // Pre-load lookup data once. Catalog imports are batch operations; we'd rather pull
        // every Category/Unit/Brand for the tenant up front than issue 3 queries per row.
        // Inactive ones are loaded too: their names are still taken.
        var categories = await db.Set<Category>().AsNoTracking()
            .ToDictionaryAsync(c => c.Name, c => (c.Id, c.IsActive), StringComparer.OrdinalIgnoreCase, ct);
        var units = await db.Set<Unit>().AsNoTracking()
            .ToDictionaryAsync(u => u.Code, u => u.Id, StringComparer.OrdinalIgnoreCase, ct);
        var brands = await db.Set<Brand>().AsNoTracking()
            .ToDictionaryAsync(b => b.Name, b => (b.Id, b.IsActive), StringComparer.OrdinalIgnoreCase, ct);
        var existing = await db.Set<Product>().AsNoTracking()
            .Select(p => new { p.Sku, p.Name, p.IsActive })
            .ToListAsync(ct);
        var skuSet = new HashSet<string>(
            existing.Where(p => p.Sku != null).Select(p => p.Sku!), StringComparer.OrdinalIgnoreCase);
        // Without a SKU the name is all there is to spot a file uploaded twice.
        var nameSet = new HashSet<string>(
            existing.Where(p => p.IsActive).Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        var barcodeSet = new HashSet<string>(
            await db.Set<ProductBarcode>().AsNoTracking().Select(b => b.Code).ToListAsync(ct),
            StringComparer.OrdinalIgnoreCase);
        var nextCategoryOrder = (await db.Set<Category>().MaxAsync(c => (int?)c.DisplayOrder, ct) ?? 0) + 1;

        var errors = new List<ImportRowError>();
        var imported = 0;
        var data = rows.Skip(1).ToList();

        for (var rowIdx = 0; rowIdx < data.Count; rowIdx++)
        {
            var line = rowIdx + 2; // 1-based + header
            var row = data[rowIdx];
            string? Get(string col) => headerIdx.TryGetValue(col, out var i) && i < row.Count
                ? row[i]?.Trim() : null;

            var sku = Get("SKU");
            var name = Get("Name");
            var categoryName = Get("Category");
            var unitCode = Get("Unit");
            var priceRaw = Get("SalePrice");

            if (string.IsNullOrWhiteSpace(sku)) sku = null;
            if (string.IsNullOrWhiteSpace(name)) { errors.Add(new(line, "Name", "Name is required.")); continue; }
            if (string.IsNullOrWhiteSpace(categoryName)) { errors.Add(new(line, "Category", "Category is required.")); continue; }
            if (string.IsNullOrWhiteSpace(unitCode)) { errors.Add(new(line, "Unit", "Unit code is required.")); continue; }

            // Checked here because one over-long value would otherwise fail the whole save.
            if (sku?.Length > 50) { errors.Add(new(line, "SKU", "SKU is longer than 50 characters.")); continue; }
            if (name.Length > 200) { errors.Add(new(line, "Name", "Name is longer than 200 characters.")); continue; }
            if (categoryName.Length > 150) { errors.Add(new(line, "Category", "Category is longer than 150 characters.")); continue; }

            if (sku is not null && skuSet.Contains(sku))
            { errors.Add(new(line, "SKU", $"SKU '{sku}' already exists.")); continue; }
            if (sku is null && nameSet.Contains(name))
            { errors.Add(new(line, "Name", $"'{name}' already exists. Give it a SKU if it is a different product.")); continue; }

            var categoryKnown = categories.TryGetValue(categoryName, out var category);
            if (categoryKnown && !category.IsActive)
            { errors.Add(new(line, "Category", $"Category '{categoryName}' is inactive.")); continue; }
            if (!categoryKnown && !request.CreateMissing)
            { errors.Add(new(line, "Category", $"Category '{categoryName}' not found. Create it first.")); continue; }
            if (!units.TryGetValue(unitCode, out var unitId))
            { errors.Add(new(line, "Unit", $"Unit code '{unitCode}' not found. Create it first.")); continue; }

            if (!decimal.TryParse(priceRaw, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var price) || price < 0)
            { errors.Add(new(line, "SalePrice", $"'{priceRaw}' is not a valid non-negative decimal.")); continue; }

            decimal? cost = null;
            var costRaw = Get("CostPrice");
            if (!string.IsNullOrWhiteSpace(costRaw))
            {
                if (!decimal.TryParse(costRaw, System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var c) || c < 0)
                { errors.Add(new(line, "CostPrice", $"'{costRaw}' is not a valid non-negative decimal.")); continue; }
                cost = c;
            }

            var brandName = Get("Brand");
            var hasBrand = !string.IsNullOrWhiteSpace(brandName);
            (Guid Id, bool IsActive) brand = default;
            var brandKnown = hasBrand && brands.TryGetValue(brandName!, out brand);
            if (brandName?.Length > 150)
            { errors.Add(new(line, "Brand", "Brand is longer than 150 characters.")); continue; }
            if (brandKnown && !brand.IsActive)
            { errors.Add(new(line, "Brand", $"Brand '{brandName}' is inactive.")); continue; }
            if (hasBrand && !brandKnown && !request.CreateMissing)
            { errors.Add(new(line, "Brand", $"Brand '{brandName}' not found. Create it first.")); continue; }

            var description = Get("Description");
            if (description?.Length > 2000)
            { errors.Add(new(line, "Description", "Description is longer than 2000 characters.")); continue; }

            var barcode = Get("Barcode");
            if (string.IsNullOrWhiteSpace(barcode)) barcode = null;
            if (barcode?.Length > 100)
            { errors.Add(new(line, "Barcode", "Barcode is longer than 100 characters.")); continue; }
            if (barcode is not null && barcodeSet.Contains(barcode))
            { errors.Add(new(line, "Barcode", $"Barcode '{barcode}' is already on another product.")); continue; }

            var trackRaw = Get("TrackStock")?.ToLowerInvariant();
            if (trackRaw is not (null or "" or "yes" or "y" or "true" or "1" or "no" or "n" or "false" or "0"))
            { errors.Add(new(line, "TrackStock", $"'{trackRaw}' is not yes or no.")); continue; }
            var trackStock = trackRaw is "yes" or "y" or "true" or "1";

            // The row is good: only now add the category and brand it needs.
            if (!categoryKnown)
            {
                category = (Guid.NewGuid(), true);
                db.Set<Category>().Add(new Category(category.Id, tenantId, categoryName, nextCategoryOrder++));
                categories[categoryName] = category;
            }
            if (hasBrand && !brandKnown)
            {
                brand = (Guid.NewGuid(), true);
                db.Set<Brand>().Add(new Brand(brand.Id, tenantId, brandName!, null, null));
                brands[brandName!] = brand;
            }
            var categoryId = category.Id;

            var product = new Product(Guid.NewGuid(), tenantId, categoryId, unitId,
                sku, name, new Money(price, "PKR"));
            if (hasBrand) product.SetBrand(brand.Id);

            // Description/Barcode are only mutable via Update(); use it to seed both.
            product.Update(categoryId, unitId, sku, name,
                string.IsNullOrWhiteSpace(description) ? null : description,
                barcode, new Money(price, "PKR"), trackStock);

            var entry = db.Set<Product>().Add(product);
            // CostPrice itself isn't mapped; these shadow columns hold it (see ProductConfiguration).
            if (cost is { } costAmount)
            {
                product.SetCostPrice(new Money(costAmount, "PKR"));
                entry.Property("CostPriceAmount").CurrentValue = costAmount;
                entry.Property("CostPriceCurrency").CurrentValue = "PKR";
            }
            if (barcode is not null)
            {
                // The till scans against this table, not the column on the product.
                db.Set<ProductBarcode>().Add(
                    new ProductBarcode(Guid.NewGuid(), tenantId, product.Id, barcode, isPrimary: true));
                barcodeSet.Add(barcode);
            }
            if (sku is not null) skuSet.Add(sku);
            nameSet.Add(name);
            imported++;
        }

        if (imported > 0) await db.SaveChangesAsync(ct);

        return new ImportResultDto(
            TotalRows: data.Count,
            ImportedRows: imported,
            SkippedRows: data.Count - imported,
            Errors: errors);
    }
}

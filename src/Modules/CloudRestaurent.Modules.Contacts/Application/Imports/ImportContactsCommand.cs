using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Application.Common.Imports;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Contacts.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Contacts.Application.Imports;

/// <summary>
/// Bulk-import customers OR suppliers from CSV.
/// Customer columns:  FullName,Phone,Email,CustomerGroup,OpeningBalance,Notes
/// Supplier columns:  FullName,Phone,Email,SupplierBusinessName,TaxNumber,OpeningBalance,Notes
/// One handler — discriminated by command's ContactType. Avoids two near-identical files.
/// </summary>
public sealed record ImportContactsCommand(string CsvContent, ContactType Type) : IRequest<ImportResultDto>, IExclusiveCommand;

public sealed class ImportContactsValidator : AbstractValidator<ImportContactsCommand>
{
    public ImportContactsValidator()
    {
        RuleFor(x => x.CsvContent).NotEmpty();
        RuleFor(x => x.Type).Must(t => t is ContactType.Customer or ContactType.Supplier)
            .WithMessage("Bulk import only supports Customer or Supplier types (not Both).");
    }
}

public sealed class ImportContactsHandler(
    IAppDbContext db, ITenantContext tenantContext, ILedgerPoster ledger)
    : IRequestHandler<ImportContactsCommand, ImportResultDto>
{
    public async Task<ImportResultDto> Handle(ImportContactsCommand request, CancellationToken ct)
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

        var requiredColumns = request.Type == ContactType.Supplier
            ? new[] { "FullName", "SupplierBusinessName" }
            : new[] { "FullName" };

        var missing = requiredColumns.Where(c => !headerIdx.ContainsKey(c)).ToList();
        if (missing.Count > 0)
            return new ImportResultDto(rows.Count - 1, 0, rows.Count - 1,
                [new ImportRowError(0, "header", $"Missing required columns: {string.Join(", ", missing)}")]);

        // For phone-uniqueness we pull all existing phones — same reasoning as the product
        // importer: cheaper than per-row queries on a typical bulk-import size of ~1k rows.
        var existing = await db.Set<Customer>().AsNoTracking()
            .Select(c => new { c.Phone, c.FullName })
            .ToListAsync(ct);
        var phoneSet = new HashSet<string>(
            existing.Where(c => c.Phone != null).Select(c => c.Phone!), StringComparer.OrdinalIgnoreCase);
        // Without a phone the name is all there is to spot a file uploaded twice.
        var nameSet = new HashSet<string>(
            existing.Select(c => c.FullName), StringComparer.OrdinalIgnoreCase);

        var groups = await db.Set<CustomerGroup>().AsNoTracking()
            .ToDictionaryAsync(g => g.Name, g => g.Id, StringComparer.OrdinalIgnoreCase, ct);

        var errors = new List<ImportRowError>();
        var imported = 0;
        var data = rows.Skip(1).ToList();

        for (var rowIdx = 0; rowIdx < data.Count; rowIdx++)
        {
            var line = rowIdx + 2;
            var row = data[rowIdx];
            string? Get(string col) => headerIdx.TryGetValue(col, out var i) && i < row.Count
                ? row[i]?.Trim() : null;

            var fullName = Get("FullName");
            if (string.IsNullOrWhiteSpace(fullName))
            { errors.Add(new(line, "FullName", "FullName is required.")); continue; }

            var phone = Get("Phone");
            if (!string.IsNullOrWhiteSpace(phone) && phoneSet.Contains(phone))
            { errors.Add(new(line, "Phone", $"Phone '{phone}' already exists.")); continue; }

            if (string.IsNullOrWhiteSpace(phone) && nameSet.Contains(fullName))
            { errors.Add(new(line, "FullName", $"'{fullName}' already exists. Add a phone number if this is someone else.")); continue; }

            // Checked here because one over-long value would otherwise fail the whole save.
            var tooLong = new (string Column, int Max)[]
                { ("FullName", 200), ("Phone", 50), ("Email", 256), ("TaxNumber", 50),
                  ("SupplierBusinessName", 200), ("Notes", 2000) }
                .Where(c => Get(c.Column)?.Length > c.Max).ToList();
            if (tooLong.Count > 0)
            { errors.Add(new(line, tooLong[0].Column, $"Longer than {tooLong[0].Max} characters.")); continue; }

            var openingBalance = 0m;
            var openingRaw = Get("OpeningBalance");
            if (!string.IsNullOrWhiteSpace(openingRaw))
            {
                if (!decimal.TryParse(openingRaw, System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out openingBalance) || openingBalance < 0)
                { errors.Add(new(line, "OpeningBalance", $"'{openingRaw}' is not a valid non-negative decimal.")); continue; }
            }

            string? supplierBusinessName = null;
            if (request.Type == ContactType.Supplier)
            {
                supplierBusinessName = Get("SupplierBusinessName");
                if (string.IsNullOrWhiteSpace(supplierBusinessName))
                { errors.Add(new(line, "SupplierBusinessName", "Required for suppliers.")); continue; }
            }

            Guid? groupId = null;
            var groupName = Get("CustomerGroup");
            if (!string.IsNullOrWhiteSpace(groupName))
            {
                if (!groups.TryGetValue(groupName, out var gid))
                { errors.Add(new(line, "CustomerGroup", $"Group '{groupName}' not found.")); continue; }
                groupId = gid;
            }

            var customer = new Customer(Guid.NewGuid(), tenantId, fullName,
                string.IsNullOrWhiteSpace(phone) ? null : phone,
                string.IsNullOrWhiteSpace(Get("Email")) ? null : Get("Email"));
            customer.SetType(request.Type);
            customer.SetSupplierBusinessName(supplierBusinessName);
            customer.SetTaxNumber(Get("TaxNumber"));
            customer.SetOpeningBalance(new Money(openingBalance, "PKR"));
            customer.SetCustomerGroup(groupId);
            var notes = Get("Notes");
            if (!string.IsNullOrWhiteSpace(notes))
                customer.Update(customer.FullName, customer.Phone, customer.Email, notes);

            db.Set<Customer>().Add(customer);
            if (!string.IsNullOrWhiteSpace(phone)) phoneSet.Add(phone);
            nameSet.Add(fullName);
            imported++;
        }

        if (imported > 0)
        {
            await db.SaveChangesAsync(ct);
            await ledger.PostCustomerOpeningBalancesAsync(tenantId, ct);
            await ledger.PostSupplierOpeningBalancesAsync(tenantId, ct);
        }

        return new ImportResultDto(
            TotalRows: data.Count,
            ImportedRows: imported,
            SkippedRows: data.Count - imported,
            Errors: errors);
    }
}

namespace CloudRestaurent.Modules.Catalog.Application.Products.Dtos;

public sealed record ProductBarcodeDto(Guid Id, string Code, bool IsPrimary);

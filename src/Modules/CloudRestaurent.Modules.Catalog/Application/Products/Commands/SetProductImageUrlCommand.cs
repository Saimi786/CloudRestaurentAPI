using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Commands;

// Lightweight update of just the image URL — the upload controller calls this
// after writing the file to disk so the full UpdateProductCommand contract
// doesn't have to be reposted from the client.
public sealed record SetProductImageUrlCommand(Guid Id, string? ImageUrl) : IRequest<Unit>;

public sealed class SetProductImageUrlHandler(IAppDbContext db)
    : IRequestHandler<SetProductImageUrlCommand, Unit>
{
    public async Task<Unit> Handle(SetProductImageUrlCommand request, CancellationToken ct)
    {
        var product = await db.Set<Product>().FirstOrDefaultAsync(p => p.Id == request.Id, ct)
            ?? throw new NotFoundException("Product", request.Id);
        product.SetImage(request.ImageUrl);
        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }
}

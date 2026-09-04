using CloudRestaurent.Application.Common.Abstractions;
using FluentValidation;
using MediatR;

namespace CloudRestaurent.Modules.Tenancy.Application.Platform;

public sealed record GetPlatformTenantsQuery(bool IncludeInactive = true)
    : IRequest<IReadOnlyList<PlatformTenantListItem>>;

public sealed record GetPlatformTenantQuery(Guid Id) : IRequest<PlatformTenantDetails>;

public sealed record CreatePlatformTenantCommand(
    string Name,
    string Slug,
    int BusinessType,
    int Plan,
    string AdminEmail,
    string AdminFullName,
    string AdminPassword,
    CreateTenantLocationInput Location) : IRequest<PlatformTenantCreated>;

public sealed record UpdatePlatformTenantCommand(Guid Id, string Name, int Plan)
    : IRequest<PlatformTenantDetails>;

public sealed record SetTenantActiveCommand(Guid Id, bool IsActive) : IRequest;

public sealed class CreatePlatformTenantValidator : AbstractValidator<CreatePlatformTenantCommand>
{
    public CreatePlatformTenantValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
        RuleFor(x => x.Slug).NotEmpty().MaximumLength(60)
            .Matches(@"^[a-z0-9][a-z0-9-]*[a-z0-9]$|^[a-z0-9]$")
            .WithMessage("Slug must be lowercase letters/digits/hyphens only, with no leading/trailing hyphen.");
        RuleFor(x => x.AdminEmail).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.AdminFullName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.AdminPassword).NotEmpty().MinimumLength(8);

        // A business must open with at least one location, and that location must come
        // with its own admin — see CreateTenantLocationInput.
        RuleFor(x => x.Location).NotNull().WithMessage("A first location is required.");
        When(x => x.Location is not null, () =>
        {
            RuleFor(x => x.Location.Name).NotEmpty().MaximumLength(200);
            RuleFor(x => x.Location.Code).NotEmpty().MaximumLength(50)
                .Matches("^[A-Za-z0-9-]+$")
                .WithMessage("Location code may only contain letters, digits, and hyphens.");
            RuleFor(x => x.Location.TimeZone).NotEmpty().MaximumLength(50);
            RuleFor(x => x.Location.AdminEmail).NotEmpty().EmailAddress().MaximumLength(256);
            RuleFor(x => x.Location.AdminFullName).NotEmpty().MaximumLength(200);
            RuleFor(x => x.Location.AdminPassword).NotEmpty().MinimumLength(8);
        });
    }
}

public sealed class UpdatePlatformTenantValidator : AbstractValidator<UpdatePlatformTenantCommand>
{
    public UpdatePlatformTenantValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(120);
    }
}

public sealed class GetPlatformTenantsHandler(IPlatformTenantService svc)
    : IRequestHandler<GetPlatformTenantsQuery, IReadOnlyList<PlatformTenantListItem>>
{
    public Task<IReadOnlyList<PlatformTenantListItem>> Handle(GetPlatformTenantsQuery q, CancellationToken ct) =>
        svc.ListAsync(q.IncludeInactive, ct);
}

public sealed class GetPlatformTenantHandler(IPlatformTenantService svc)
    : IRequestHandler<GetPlatformTenantQuery, PlatformTenantDetails>
{
    public Task<PlatformTenantDetails> Handle(GetPlatformTenantQuery q, CancellationToken ct) =>
        svc.GetAsync(q.Id, ct);
}

public sealed class CreatePlatformTenantHandler(IPlatformTenantService svc)
    : IRequestHandler<CreatePlatformTenantCommand, PlatformTenantCreated>
{
    public Task<PlatformTenantCreated> Handle(CreatePlatformTenantCommand c, CancellationToken ct) =>
        svc.CreateAsync(new CreatePlatformTenantInput(
            c.Name, c.Slug, c.BusinessType, c.Plan,
            c.AdminEmail, c.AdminFullName, c.AdminPassword, c.Location), ct);
}

public sealed class UpdatePlatformTenantHandler(IPlatformTenantService svc)
    : IRequestHandler<UpdatePlatformTenantCommand, PlatformTenantDetails>
{
    public Task<PlatformTenantDetails> Handle(UpdatePlatformTenantCommand c, CancellationToken ct) =>
        svc.UpdateAsync(c.Id, new UpdatePlatformTenantInput(c.Name, c.Plan), ct);
}

public sealed class SetTenantActiveHandler(IPlatformTenantService svc)
    : IRequestHandler<SetTenantActiveCommand>
{
    public async Task Handle(SetTenantActiveCommand c, CancellationToken ct) =>
        await svc.SetActiveAsync(c.Id, c.IsActive, ct);
}

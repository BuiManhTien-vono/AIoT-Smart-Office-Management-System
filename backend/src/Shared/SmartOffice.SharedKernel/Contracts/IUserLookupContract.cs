namespace SmartOffice.SharedKernel.Contracts;

/// <summary>
/// Cross-module read-only contract to resolve system user display names
/// (e.g. Security officer who resolved an incident) without violating Modular Monolith isolation.
/// </summary>
public interface IUserLookupContract
{
    Task<string?> GetUserFullNameAsync(Guid userId, CancellationToken cancellationToken = default);
}

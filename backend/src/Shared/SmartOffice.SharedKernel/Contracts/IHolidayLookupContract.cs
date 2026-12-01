namespace SmartOffice.SharedKernel.Contracts;

/// <summary>
/// Cross-module read-only contract for checking configured company/public holidays
/// without violating Modular Monolith schema boundaries.
/// </summary>
public interface IHolidayLookupContract
{
    Task<bool> IsHolidayAsync(DateOnly date, CancellationToken cancellationToken = default);
}

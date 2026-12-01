namespace SmartOffice.SharedKernel.Contracts;

/// <summary>
/// Cross-module read-only contract for checking whether Night Guard Mode
/// (19:00-06:30 VN time, weekends, or public holidays) is active.
/// </summary>
public interface INightGuardLookupContract
{
    Task<bool> IsNightGuardActiveAsync(DateTimeOffset? checkTimeUtc = null, CancellationToken cancellationToken = default);
}

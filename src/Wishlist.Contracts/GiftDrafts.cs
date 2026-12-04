namespace Wishlist.Contracts;

public record GiftDraftVariant(string? Title, string? Url, string? Price, string? Description);
public record GiftDraftFields(string? Title, string? Url, string? Price, string? Comment,
    Guid[]? CompanyIds, bool Unlimited, GiftDraftVariant[]? Variants);
public record GiftDraftCreate(Guid Id, GiftDraftFields Fields, byte[]? Photo = null, bool RemovePhoto = false);
public record GiftDraftUpdate(int Version, Guid MutationId, GiftDraftFields Fields,
    byte[]? Photo = null, bool RemovePhoto = false);
public record GiftDraftPublish(int Version);
public record GiftDraftSummary(Guid Id, int Version, DateTimeOffset UpdatedAt, string? Title, string? PhotoUrl);
public record GiftDraftDto(Guid Id, int Version, DateTimeOffset UpdatedAt, string? Title, string? PhotoUrl,
    GiftDraftFields Fields);

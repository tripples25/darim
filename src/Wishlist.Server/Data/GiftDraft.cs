using Microsoft.EntityFrameworkCore;

namespace Wishlist.Server.Data;

public sealed class GiftDraft
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public int Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? MutationId { get; set; }
    public string? FieldsJson { get; set; }
    public string? Title { get; set; }
    public Guid? PhotoVersion { get; set; }
    public Guid? PublishedGiftId { get; set; }

    public static void Configure(ModelBuilder model)
    {
        var draft = model.Entity<GiftDraft>();
        draft.HasKey(x => new { x.OwnerId, x.Id });
        draft.HasOne<AppUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        draft.HasIndex(x => new { x.OwnerId, x.UpdatedAt });
        draft.Property(x => x.FieldsJson).HasColumnType("jsonb");
        draft.Property(x => x.Title).HasMaxLength(160);

        var photo = model.Entity<GiftDraftPhoto>();
        photo.HasKey(x => new { x.OwnerId, x.DraftId });
        photo.HasOne<GiftDraft>().WithOne().HasForeignKey<GiftDraftPhoto>(x => new { x.OwnerId, x.DraftId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class GiftDraftPhoto
{
    public Guid OwnerId { get; set; }
    public Guid DraftId { get; set; }
    public required byte[] Data { get; set; }
    public required string ContentType { get; set; }
}

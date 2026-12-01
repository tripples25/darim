using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wishlist.Contracts;
using Wishlist.Core;
using Wishlist.Server.Data;

namespace Wishlist.Server.Services;

public sealed class GiftDraftService(AppDb db, GiftService gifts)
{
    public async Task<GiftDraftSummary[]> List(Guid owner, CancellationToken ct)
    {
        var rows = await db.GiftDrafts.Where(d => d.OwnerId == owner && d.FieldsJson != null)
            .OrderByDescending(d => d.UpdatedAt).ThenBy(d => d.Id)
            .Select(d => new { d.Id, d.Version, d.UpdatedAt, d.Title, d.PhotoVersion }).ToArrayAsync(ct);
        return rows.Select(d => new GiftDraftSummary(d.Id, d.Version, d.UpdatedAt, d.Title,
            PhotoUrl(d.Id, d.PhotoVersion))).ToArray();
    }

    public async Task<GiftDraftDto> Get(Guid owner, Guid id, CancellationToken ct)
    {
        var draft = await db.GiftDrafts.AsNoTracking().SingleOrDefaultAsync(
            d => d.OwnerId == owner && d.Id == id && d.FieldsJson != null, ct);
        return View(draft ?? throw NotFound());
    }

    public async Task<GiftDraftDto> Create(Guid owner, GiftDraftCreate input, CancellationToken ct)
    {
        if (input.Id == Guid.Empty)
            throw new RuleException("Укажите идентификатор черновика.", 400);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "GiftDrafts" ("OwnerId", "Id", "Version", "UpdatedAt")
            VALUES ({owner}, {input.Id}, 0, {DateTimeOffset.UtcNow})
            ON CONFLICT ("OwnerId", "Id") DO NOTHING
            """, ct);
        var draft = await Lock(owner, input.Id, ct);
        if (draft.Version != 0)
        {
            EnsureActive(draft);
            EnsureVersion(draft, 1);
            return View(draft);
        }
        await Save(draft, input.Fields, input.Photo, input.RemovePhoto, null, ct);
        await tx.CommitAsync(ct);
        return View(draft);
    }

    public async Task<GiftDraftDto> Update(Guid owner, Guid id, GiftDraftUpdate input, CancellationToken ct)
    {
        if (input.MutationId == Guid.Empty)
            throw new RuleException("Укажите идентификатор изменения.", 400);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var draft = await Lock(owner, id, ct);
        EnsureActive(draft);
        if (draft.MutationId == input.MutationId && draft.Version - 1 == input.Version)
            return View(draft);
        EnsureVersion(draft, input.Version);
        await Save(draft, input.Fields, input.Photo, input.RemovePhoto, input.MutationId, ct);
        await tx.CommitAsync(ct);
        return View(draft);
    }

    public async Task Delete(Guid owner, Guid id, int version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var draft = await Lock(owner, id, ct);
        if (draft.FieldsJson == null && draft.PublishedGiftId == null && draft.Version - 1 == version)
            return;
        EnsureActive(draft);
        EnsureVersion(draft, version);
        Finish(draft, await FindPhoto(draft, ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<GiftDto> Publish(Guid owner, Guid id, int version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var draft = await Lock(owner, id, ct);
        if (draft.PublishedGiftId is { } existing && draft.Version - 1 == version)
            return await gifts.FindOwned(owner, existing) ?? throw NotFound();
        EnsureActive(draft);
        EnsureVersion(draft, version);

        var fields = Fields(draft);
        var variants = fields.Variants?.Select(v => new GiftVariantInput(null, v.Title ?? "",
            NormalizeUrl(v.Url), ParsePrice(v.Price), v.Description)).ToArray();
        var hasVariants = variants?.Length > 0;
        var input = new GiftWriteInput(fields.Title ?? "", hasVariants ? null : NormalizeUrl(fields.Url),
            hasVariants ? null : ParsePrice(fields.Price), fields.Comment,
            Visibility: new(false, fields.CompanyIds ?? []), Unlimited: fields.Unlimited, Variants: variants);
        var photo = await FindPhoto(draft, ct);
        var gift = await gifts.CreateWithPhoto(owner, input, photo, ct);
        Finish(draft, photo);
        draft.PublishedGiftId = gift.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return gift;
    }

    public async Task<GiftDraftPhoto?> Photo(Guid owner, Guid id, Guid version, CancellationToken ct)
    {
        return await db.GiftDraftPhotos.AsNoTracking().SingleOrDefaultAsync(photo =>
            photo.OwnerId == owner && photo.DraftId == id && db.GiftDrafts.Any(draft =>
                draft.OwnerId == owner && draft.Id == id && draft.PhotoVersion == version &&
                draft.FieldsJson != null), ct);
    }

    private async Task Save(GiftDraft draft, GiftDraftFields fields, byte[]? photo, bool removePhoto,
        Guid? mutationId, CancellationToken ct)
    {
        Validate(fields);
        if (photo != null && removePhoto)
            throw new RuleException("Выберите замену или удаление фотографии.", 400);

        if (photo != null || removePhoto)
        {
            var existing = await FindPhoto(draft, ct);
            if (photo != null)
            {
                var (data, contentType) = await GiftPhotoOptimizer.Optimize(photo, ct);
                if (existing == null)
                    db.GiftDraftPhotos.Add(new() { OwnerId = draft.OwnerId, DraftId = draft.Id,
                        Data = data, ContentType = contentType });
                else
                {
                    existing.Data = data;
                    existing.ContentType = contentType;
                }
                draft.PhotoVersion = Guid.NewGuid();
            }
            else
            {
                if (existing != null) db.GiftDraftPhotos.Remove(existing);
                draft.PhotoVersion = null;
            }
        }

        draft.FieldsJson = JsonSerializer.Serialize(fields);
        draft.Title = fields.Title?.Trim();
        draft.UpdatedAt = DateTimeOffset.UtcNow;
        draft.Version++;
        draft.MutationId = mutationId;
        await db.SaveChangesAsync(ct);
    }

    private static void Validate(GiftDraftFields? fields)
    {
        if (fields == null || fields.Title?.Length > 160 || fields.Url?.Length > 2048 ||
            fields.Price?.Length > 64 || fields.Comment?.Length > 2000 || fields.Variants?.Length > 100 ||
            fields.CompanyIds?.Length > 500 || fields.Variants?.Any(v => v == null ||
                v.Title?.Length > 160 || v.Url?.Length > 2048 || v.Price?.Length > 64 ||
                v.Description?.Length > 2000) == true)
            throw new RuleException("Проверьте размеры полей черновика.", 400);
    }

    private static string? NormalizeUrl(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Contains("://", StringComparison.Ordinal)) return value;
        return "https://" + (value.StartsWith("//", StringComparison.Ordinal) ? value[2..] : value);
    }

    private static decimal? ParsePrice(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!decimal.TryParse(raw.Replace(',', '.'), NumberStyles.AllowLeadingSign |
            NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var price) || decimal.Round(price, 2) != price)
            throw new RuleException("Укажите корректную цену с точностью до копеек.", 400);
        return price;
    }

    private async Task<GiftDraft> Lock(Guid owner, Guid id, CancellationToken ct)
        => await db.GiftDrafts.FromSqlInterpolated($"""
            SELECT * FROM "GiftDrafts" WHERE "OwnerId" = {owner} AND "Id" = {id} FOR UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw NotFound();

    private Task<GiftDraftPhoto?> FindPhoto(GiftDraft draft, CancellationToken ct)
        => draft.PhotoVersion == null ? Task.FromResult<GiftDraftPhoto?>(null)
            : db.GiftDraftPhotos.FindAsync([draft.OwnerId, draft.Id], ct).AsTask();

    private void Finish(GiftDraft draft, GiftDraftPhoto? photo)
    {
        if (photo != null) db.GiftDraftPhotos.Remove(photo);
        draft.FieldsJson = null;
        draft.Title = null;
        draft.PhotoVersion = null;
        draft.MutationId = null;
        draft.Version++;
    }

    private static void EnsureActive(GiftDraft draft)
    {
        if (draft.FieldsJson == null) throw NotFound();
    }

    private static void EnsureVersion(GiftDraft draft, int version)
    {
        if (draft.Version != version)
            throw new RuleException("Черновик изменился на другом устройстве.", 409);
    }

    private static RuleException NotFound() => new("Черновик не найден.", 404);

    private static string? PhotoUrl(Guid id, Guid? version)
        => version == null ? null : $"/api/gift-drafts/{id}/photo/{version}";

    private static GiftDraftFields Fields(GiftDraft draft)
        => JsonSerializer.Deserialize<GiftDraftFields>(draft.FieldsJson!)!;

    private static GiftDraftDto View(GiftDraft draft)
        => new(draft.Id, draft.Version, draft.UpdatedAt, draft.Title, PhotoUrl(draft.Id, draft.PhotoVersion),
            Fields(draft));
}

using Microsoft.EntityFrameworkCore;
using Countinghouse.Domain.Data;
using Countinghouse.Domain.Entities;

namespace Countinghouse.Domain.Services;

// What points at a category. Scheduled counts both single entries and recurring payments.
public sealed record CategoryUsage(int Transactions, int Rules, int Scheduled)
{
    public static readonly CategoryUsage None = new(0, 0, 0);
    public bool Any => Transactions + Rules + Scheduled > 0;
}

public class CategoryService(IDbContextFactory<CountinghouseContext> factory)
{
    public async Task<List<Category>> GetCategoriesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Categories.AsNoTracking()
            .Include(c => c.ParentCategory)
            .OrderBy(c => c.ParentCategory!.Name ?? c.Name)
            .ThenBy(c => c.ParentCategoryId == null ? 0 : 1)
            .ThenBy(c => c.Name)
            .ToListAsync();
    }

    public async Task<(Category? Category, string? Error)> CreateAsync(
        string name, CategoryType type, int? parentCategoryId)
    {
        name = name.Trim();
        if (name.Length == 0)
            return (null, "Name is required.");

        await using var db = await factory.CreateDbContextAsync();
        var exists = await db.Categories
            .AnyAsync(c => c.ParentCategoryId == parentCategoryId && c.Name == name);
        if (exists)
            return (null, $"A category named \"{name}\" already exists there.");

        var category = new Category { Name = name, CategoryType = type, ParentCategoryId = parentCategoryId };
        db.Categories.Add(category);
        await db.SaveChangesAsync();
        return (category, null);
    }

    public async Task<string?> UpdateAsync(Category edited)
    {
        edited.Name = edited.Name.Trim();
        if (edited.Name.Length == 0)
            return "Name is required.";

        await using var db = await factory.CreateDbContextAsync();
        var duplicate = await db.Categories.AnyAsync(c =>
            c.Id != edited.Id && c.ParentCategoryId == edited.ParentCategoryId && c.Name == edited.Name);
        if (duplicate)
            return $"A category named \"{edited.Name}\" already exists there.";

        var category = await db.Categories.FirstAsync(c => c.Id == edited.Id);
        category.Name = edited.Name;
        category.CategoryType = edited.CategoryType;
        await db.SaveChangesAsync();
        return null;
    }

    // Deleting a category leaves its transactions uncategorized (FK is SetNull).
    // Categories with subcategories can't be deleted until the children are removed.
    public async Task<string?> DeleteAsync(int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var hasChildren = await db.Categories.AnyAsync(c => c.ParentCategoryId == id);
        if (hasChildren)
            return "Delete or merge its subcategories first.";

        // The database refuses this too, but as an exception.
        if (await db.CategoryRules.AnyAsync(r => r.CategoryId == id))
            return "Categorization rules use this category. Merge it into another one to keep them, or delete the rules first.";

        var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id);
        if (category is null)
            return null;

        var inUse = await db.Transactions.Where(t => t.CategoryId == id).ToListAsync();
        foreach (var txn in inUse)
            txn.AssignCategory(null, CategorySource.None);

        db.Categories.Remove(category);
        await db.SaveChangesAsync();
        return null;
    }

    // Categories nothing points at are absent from the result.
    public async Task<Dictionary<int, CategoryUsage>> GetUsageAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await GetUsageAsync(db);
    }

    private static async Task<Dictionary<int, CategoryUsage>> GetUsageAsync(CountinghouseContext db)
    {
        var transactions = await CountAsync(db.Transactions.Select(t => t.CategoryId));
        var rules = await CountAsync(db.CategoryRules.Select(r => (int?)r.CategoryId));
        var entries = await CountAsync(db.ScheduledTransactions.Select(s => s.CategoryId));
        var series = await CountAsync(db.ScheduledSeries.Select(s => s.CategoryId));

        return transactions.Keys.Union(rules.Keys).Union(entries.Keys).Union(series.Keys)
            .ToDictionary(id => id, id => new CategoryUsage(
                transactions.GetValueOrDefault(id),
                rules.GetValueOrDefault(id),
                entries.GetValueOrDefault(id) + series.GetValueOrDefault(id)));

        static Task<Dictionary<int, int>> CountAsync(IQueryable<int?> ids) =>
            ids.Where(id => id != null)
                .GroupBy(id => id!.Value)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count);
    }

    // Moves everything that points at one category to another, then deletes the first.
    //
    // Where each category came from is left alone: a history guess is still a guess after its
    // category is renamed, and merging must not turn it into a choice the user made.
    public async Task<string?> MergeAsync(int sourceId, int targetId)
    {
        if (sourceId == targetId)
            return "Choose a different category to merge into.";

        await using var db = await factory.CreateDbContextAsync();
        await using var dbTransaction = await db.Database.BeginTransactionAsync();

        var source = await db.Categories.FirstOrDefaultAsync(c => c.Id == sourceId);
        if (source is null || !await db.Categories.AnyAsync(c => c.Id == targetId))
            return "One of those categories no longer exists.";
        if (IsAdjustment(source))
            return $"\"{source.Name}\" is used by the app for balance corrections and can't be merged away.";
        if (await db.Categories.AnyAsync(c => c.ParentCategoryId == sourceId))
            return "Delete or merge its subcategories first.";

        await db.Transactions.Where(t => t.CategoryId == sourceId)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.CategoryId, targetId));
        await db.CategoryRules.Where(r => r.CategoryId == sourceId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.CategoryId, targetId));
        await db.ScheduledTransactions.Where(s => s.CategoryId == sourceId)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.CategoryId, targetId));
        await db.ScheduledSeries.Where(s => s.CategoryId == sourceId)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.CategoryId, targetId));

        db.Categories.Remove(source);
        await db.SaveChangesAsync();
        await dbTransaction.CommitAsync();
        return null;
    }

    // The categories that could go without anything noticing: nothing points at them or at
    // anything below them.
    public static List<Category> FindUnused(
        IReadOnlyCollection<Category> categories, IReadOnlyDictionary<int, CategoryUsage> usage)
    {
        var children = categories.ToLookup(c => c.ParentCategoryId);
        return categories.Where(IsUnused).ToList();

        bool IsUnused(Category category) =>
            !usage.ContainsKey(category.Id) && !IsAdjustment(category) && children[category.Id].All(IsUnused);
    }

    // Deletes the given categories, skipping any that gained a use since the caller looked or
    // that still has a subcategory being kept. Returns how many went.
    public async Task<int> RemoveUnusedAsync(IReadOnlyCollection<int> ids)
    {
        await using var db = await factory.CreateDbContextAsync();
        var remaining = await db.Categories.ToListAsync();
        var unused = FindUnused(remaining, await GetUsageAsync(db)).Where(c => ids.Contains(c.Id)).ToList();

        // Subcategories first, so a parent goes only once everything under it has.
        var removed = 0;
        while (unused.FirstOrDefault(c => remaining.All(r => r.ParentCategoryId != c.Id)) is { } leaf)
        {
            unused.Remove(leaf);
            remaining.Remove(leaf);
            db.Categories.Remove(leaf);
            removed++;
        }

        await db.SaveChangesAsync();
        return removed;
    }

    // Found by name and recreated on demand (AccountService), so removing it would only bring
    // back an empty one.
    private static bool IsAdjustment(Category category) =>
        category.ParentCategoryId is null && category.Name == AccountService.AdjustmentCategoryName;
}

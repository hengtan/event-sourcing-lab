using MongoDB.Driver;

namespace Lab.Identity.Host;

public sealed class MongoCustomerStore : ICustomerStore
{
    private readonly IMongoCollection<Customer> _customers;

    public MongoCustomerStore(IMongoClient client, string database)
    {
        Lab.Mongo.MongoConventions.Register();
        _customers = client.GetDatabase(database).GetCollection<Customer>("customers");
        _customers.Indexes.CreateOne(new CreateIndexModel<Customer>(
            Builders<Customer>.IndexKeys.Ascending(c => c.Email), new CreateIndexOptions { Unique = true }));
        _customers.Indexes.CreateOne(new CreateIndexModel<Customer>(
            Builders<Customer>.IndexKeys.Ascending(c => c.Pending).Ascending(c => c.PendingSince)));
    }

    public async Task<bool> TryInsertAsync(Customer customer, CancellationToken ct)
    {
        try
        {
            await _customers.InsertOneAsync(customer, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<Customer?> FindByEmailAsync(string email, CancellationToken ct) =>
        await _customers.Find(c => c.Email == email).FirstOrDefaultAsync(ct);

    public async Task<Customer?> GetAsync(Guid id, CancellationToken ct) =>
        await _customers.Find(c => c.Id == id).FirstOrDefaultAsync(ct);

    public Task SaveAsync(Customer customer, CancellationToken ct) =>
        customer.Pending
            ? _customers.ReplaceOneAsync(c => c.Id == customer.Id && c.PasswordChangedAt == customer.PasswordChangedAt && c.Pending, customer, cancellationToken: ct)
            : _customers.ReplaceOneAsync(c => c.Id == customer.Id && c.PasswordChangedAt == customer.PasswordChangedAt, customer, cancellationToken: ct);

    public async Task<bool> ChangePasswordAsync(Customer customer, DateTimeOffset? expectedPasswordChangedAt, CancellationToken ct)
    {
        var update = Builders<Customer>.Update
            .Set(c => c.PasswordHash, customer.PasswordHash)
            .Set(c => c.FailedAttempts, customer.FailedAttempts)
            .Set(c => c.LockedUntil, customer.LockedUntil)
            .Set(c => c.PasswordChangedAt, customer.PasswordChangedAt);
        var result = await _customers.UpdateOneAsync(c => c.Id == customer.Id && c.PasswordChangedAt == expectedPasswordChangedAt, update, cancellationToken: ct);
        return result.MatchedCount == 1;
    }

    public async Task<int> DeletePendingOlderThanAsync(DateTimeOffset cutoff, DateTimeOffset now, CancellationToken ct)
    {
        var filter = Builders<Customer>.Filter;
        await _customers.UpdateManyAsync(
            filter.And(filter.Eq(c => c.Pending, true), filter.Eq(c => c.PendingSince, null)),
            Builders<Customer>.Update.Set(c => c.PendingSince, now),
            cancellationToken: ct);
        var deleted = await _customers.DeleteManyAsync(filter.And(filter.Eq(c => c.Pending, true), filter.Lt(c => c.PendingSince, cutoff)), ct);
        return (int)deleted.DeletedCount;
    }
}

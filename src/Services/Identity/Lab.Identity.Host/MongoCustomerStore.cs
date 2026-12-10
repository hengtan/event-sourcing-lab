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
        _customers.ReplaceOneAsync(c => c.Id == customer.Id, customer, cancellationToken: ct);
}

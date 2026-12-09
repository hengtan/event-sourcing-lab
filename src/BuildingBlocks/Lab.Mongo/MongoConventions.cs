using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

namespace Lab.Mongo;

public static class MongoConventions
{
    private static readonly Lock Gate = new();
    private static bool _registered;

    /// <summary>Guids as standard UUIDs (driver 3.x refuses an unspecified representation), money as Decimal128, timestamps as strings. Idempotent, call before the first client.</summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (_registered)
            {
                return;
            }

            BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
            BsonSerializer.TryRegisterSerializer(new DecimalSerializer(BsonType.Decimal128));
            BsonSerializer.TryRegisterSerializer(new DateTimeOffsetSerializer(BsonType.String));
            _registered = true;
        }
    }
}

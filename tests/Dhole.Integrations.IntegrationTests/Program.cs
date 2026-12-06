using Dhole.Integrations.Persistence.Repositories;
using Dhole.Integrations.Domain.Webhooks;
using Npgsql;
using System.Security.Cryptography;
using System.Text;
var cs=Environment.GetEnvironmentVariable("INTEGRATIONS_TEST_POSTGRES") ?? throw new InvalidOperationException("Isolated test DB required");
await using var db=NpgsqlDataSource.Create(cs);
var id=Guid.NewGuid();
await using(var cmd=db.CreateCommand("INSERT INTO integrations.subscriptions(id,provider,product,enabled,auth_method) VALUES(@id,'synthetic','booking-status',true,'oauth2')"))
{cmd.Parameters.AddWithValue("id",id);await cmd.ExecuteNonQueryAsync();}
var repo=new PostgresWebhookRepository(db);
var bytes=Encoding.UTF8.GetBytes("{}");
var hash=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
var results=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>repo.SaveAsync(new Receipt(Guid.NewGuid(),id,"body:"+hash,hash,bytes,DateTimeOffset.UtcNow),default)));
if(results.Count(r=>r==ReceiptResult.Accepted)!=1 || results.Count(r=>r==ReceiptResult.Duplicate)!=11)throw new Exception("Concurrent deduplication failed");
await using var check=db.CreateCommand("SELECT count(*) FROM integrations.outbox o JOIN integrations.webhook_receipts r ON o.receipt_id=r.id WHERE r.subscription_id=@id");
check.Parameters.AddWithValue("id",id);
if(Convert.ToInt64(await check.ExecuteScalarAsync())!=1)throw new Exception("Outbox cardinality failed");
Console.WriteLine("PostgreSQL concurrent receipt integration test passed.");

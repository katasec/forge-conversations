using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using ForgeMission.ConversationHost.Api;
using ForgeMission.ConversationHost.Grains;
using ForgeMission.ConversationHost.Messaging.Ingress;
using ForgeMission.ConversationHost.Persistence;
using ForgeMission.Conversations.Contracts;
using Orleans.Configuration;

// Conversation Host composes storage, Orleans, local-run ingress, and the HTTP/SSE reads.
var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, ConversationContractsJsonContext.Default));
builder.Services.AddConversationReadAuth(builder.Configuration);

var storageOptions = builder.Configuration.GetSection("ConversationStorage").Get<ConversationStorageOptions>()
    ?? new ConversationStorageOptions();
// Fail startup if the selected credential path is incomplete — never silently fall back.
storageOptions.Validate();
builder.Services.AddSingleton(storageOptions);

var tableServiceClient = BuildTableServiceClient(storageOptions);
var blobServiceClient = BuildBlobServiceClient(storageOptions);
builder.Services.AddSingleton(tableServiceClient);
builder.Services.AddSingleton(blobServiceClient);
builder.Services.AddSingleton<IConversationEventStore, AzureTableConversationEventStore>();
builder.Services.AddSingleton<IProjectMissionConversationDirectoryStore, AzureTableProjectMissionConversationDirectoryStore>();
// Phase 54 Task 8: the one Blob seam (claim-check bodies) and the one hydration seam.
builder.Services.AddSingleton<IConversationBodyStore, AzureBlobConversationBodyStore>();
builder.Services.AddSingleton<ConversationBodyHydrator>();
builder.Services.AddSingleton(TimeProvider.System);

// Phase 54 F1/F2: grain observers feed this Host's hub; the renewal keeps them subscribed.
builder.Services.AddSingleton<ConversationEventHub>();
builder.Services.AddSingleton<IConversationEventFeed>(sp => sp.GetRequiredService<ConversationEventHub>());
builder.Services.AddHostedService<ConversationObserverRenewal>();
builder.Services.AddSingleton<ConversationSseWriter>();

// Commands arrive on conversation-ingress and are answered on conversation-reply.
builder.Services.AddSingleton<ConversationCommandMessages>();
builder.AddConversationIngress();

builder.UseOrleans(siloBuilder =>
{
    siloBuilder.UseAzureStorageClustering(options => options.TableServiceClient = tableServiceClient);
    siloBuilder.Configure<ClusterOptions>(options =>
    {
        options.ClusterId = storageOptions.OrleansClusterId;
        options.ServiceId = storageOptions.OrleansServiceId;
    });
    // ConversationGrain is a journaled grain whose CustomStorage adapter is the event store: its
    // state row, events and receipts commit together in the conversation's event partition.
    siloBuilder.AddCustomStorageBasedLogConsistencyProvider(ConversationGrain.LogConsistencyProviderName);
    siloBuilder.UseAzureTableReminderService(options =>
    {
        options.TableServiceClient = tableServiceClient;
        options.TableName = "OrleansConversationReminders";
    });
});

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapConversationApi();
app.MapGet("/health", () => Results.Ok());

app.Run();

// Selects exactly one credential path: a non-empty ConnectionString (Kind/Azurite), otherwise the
// endpoint with DefaultAzureCredential (production managed identity). storageOptions.Validate()
// above already guarantees whichever path is selected here is complete.
static TableServiceClient BuildTableServiceClient(ConversationStorageOptions options)
    => !string.IsNullOrWhiteSpace(options.ConnectionString)
        ? new TableServiceClient(options.ConnectionString)
        : new TableServiceClient(new Uri(options.TableEndpoint!), new DefaultAzureCredential());

static BlobServiceClient BuildBlobServiceClient(ConversationStorageOptions options)
    => !string.IsNullOrWhiteSpace(options.ConnectionString)
        ? new BlobServiceClient(options.ConnectionString)
        : new BlobServiceClient(new Uri(options.BlobEndpoint!), new DefaultAzureCredential());

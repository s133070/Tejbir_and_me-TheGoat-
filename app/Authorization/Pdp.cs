using System.Text.Json;
using OpenFga.Sdk.Client;
using OpenFga.Sdk.Client.Model;
using OpenFga.Sdk.Configuration;
using OpenFga.Sdk.Model;

namespace Unbreakable.Authorization;

// De Policy Decision Point (PDP) is OpenFGA. Deze klasse is het enige stuk code dat met OpenFGA praat.
// De API (de Policy Enforcement Point) vraagt hier enkel "mag dit?" en voert het antwoord uit;
// de regels zelf (wie mag lezen, wie mag verwijderen) staan in het model, niet in de API.
public class Pdp
{
    public const string StoreName = "unbreakable";

    private readonly ILogger<Pdp> _logger;
    private readonly string _apiUrl;
    private readonly string _apiKey;
    private OpenFgaClient _client;

    public Pdp(IConfiguration configuration, ILogger<Pdp> logger)
    {
        _logger = logger;
        _apiUrl = configuration["OpenFga:ApiUrl"] ?? "http://openfga:8080";
        _apiKey = configuration["OpenFga:ApiKey"];
    }

    // Bij het opstarten: store zoeken (of aanmaken) en het autorisatiemodel uit Authorization/model.json wegschrijven.
    // OpenFGA bewaart elk model als nieuwe, onveranderlijke versie; we gebruiken altijd de versie die we net schreven.
    public async Task InitializeAsync()
    {
        var client = new OpenFgaClient(Configuration());

        var stores = await client.ListStores(new ClientListStoresRequest());
        var store = stores.Stores.FirstOrDefault(s => s.Name == StoreName);
        string storeId;
        if (store != null)
        {
            storeId = store.Id;
        }
        else
        {
            var created = await client.CreateStore(new ClientCreateStoreRequest { Name = StoreName });
            storeId = created.Id;
            _logger.LogInformation("OpenFGA-store {Store} aangemaakt ({Id})", StoreName, storeId);
        }
        client.StoreId = storeId;

        var modelJson = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Authorization", "model.json"));
        var model = JsonSerializer.Deserialize<ClientWriteAuthorizationModelRequest>(modelJson);
        var written = await client.WriteAuthorizationModel(model);
        client.AuthorizationModelId = written.AuthorizationModelId;
        _logger.LogInformation("OpenFGA-model {Model} actief in store {Store}", written.AuthorizationModelId, storeId);

        _client = client;
    }

    private ClientConfiguration Configuration()
    {
        var configuration = new ClientConfiguration { ApiUrl = _apiUrl };
        if (!string.IsNullOrEmpty(_apiKey))
        {
            // OpenFGA staat op "preshared key": zonder deze sleutel weigert hij elk verzoek.
            configuration.Credentials = new Credentials
            {
                Method = CredentialsMethod.ApiToken,
                Config = new CredentialsConfig { ApiToken = _apiKey }
            };
        }
        return configuration;
    }

    private OpenFgaClient Client => _client ?? throw new InvalidOperationException("OpenFGA is nog niet klaar.");

    // Keycloak bewaart gebruikersnamen in kleine letters; zo zijn "Tejbir" en "tejbir" dezelfde gebruiker.
    private static string User(string username) => "user:" + username.ToLowerInvariant();
    private static string Message(int id) => "message:" + id;

    // "Mag <user> <relatie> op message:<id>?"  bv. Check(user:tejbir, can_read, message:42)
    public async Task<bool> CheckAsync(string username, string relation, int messageId)
    {
        var response = await Client.Check(new ClientCheckRequest
        {
            User = User(username),
            Relation = relation,
            Object = Message(messageId)
        });
        return response.Allowed == true;
    }

    // "Op welke berichten heeft <user> <relatie>?" Voor inbox, zoeken en export: de API vraagt de lijst
    // aan de PDP en haalt daarna enkel die berichten uit de databank.
    public async Task<List<int>> ListMessagesAsync(string username, string relation)
    {
        var response = await Client.ListObjects(new ClientListObjectsRequest
        {
            User = User(username),
            Relation = relation,
            Type = "message"
        });
        return response.Objects
            .Select(o => int.Parse(o["message:".Length..]))
            .ToList();
    }

    // Bij een nieuw bericht: de feiten wegschrijven als tuples.
    //   (user:<afzender>,  sender,    message:<id>)
    //   (user:<ontvanger>, recipient, message:<id>)
    // Bestaat een tuple al (bv. bij het opnieuw synchroniseren), dan wordt hij genegeerd.
    public async Task WriteMessageTuplesAsync(int messageId, string sender, string recipient)
    {
        await Client.Write(new ClientWriteRequest
        {
            Writes = Tuples(messageId, sender, recipient)
        }, new ClientWriteOptions
        {
            Conflict = new ConflictOptions { OnDuplicateWrites = OnDuplicateWrites.Ignore }
        });
    }

    // Bij verwijderen: de tuples mee weghalen, zodat de PDP geen rechten meer kent op een bericht dat niet meer bestaat.
    public async Task DeleteMessageTuplesAsync(int messageId, string sender, string recipient)
    {
        await Client.Write(new ClientWriteRequest
        {
            Deletes = Tuples(messageId, sender, recipient)
                .Select(t => new ClientTupleKeyWithoutCondition { User = t.User, Relation = t.Relation, Object = t.Object })
                .ToList()
        }, new ClientWriteOptions
        {
            Conflict = new ConflictOptions { OnMissingDeletes = OnMissingDeletes.Ignore }
        });
    }

    private static List<ClientTupleKey> Tuples(int messageId, string sender, string recipient) =>
    [
        new ClientTupleKey { User = User(sender), Relation = "sender", Object = Message(messageId) },
        new ClientTupleKey { User = User(recipient), Relation = "recipient", Object = Message(messageId) }
    ];
}

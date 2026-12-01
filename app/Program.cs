using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Unbreakable.Authorization;
using Unbreakable.Data;
using Unbreakable.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<UnbreakableContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Unbreakable")));

// Inloggen via Keycloak (OpenID Connect). De SPA stuurt een access token mee als
// "Authorization: Bearer ...". We controleren de handtekening (publieke sleutel van Keycloak),
// de uitgever (issuer), de vervaldatum en voor welke client het token gemaakt is.
var authority = builder.Configuration["Keycloak:Authority"];
var clientId = builder.Configuration["Keycloak:ClientId"];

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.MapInboundClaims = false;            // claimnamen houden zoals Keycloak ze geeft
        options.TokenValidationParameters.ValidIssuer = authority;
        options.TokenValidationParameters.ValidateAudience = false; // Keycloak zet geen aud voor een SPA-client; we controleren azp hieronder
        options.TokenValidationParameters.NameClaimType = "preferred_username";
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        options.Events = new JwtBearerEvents
        {
            // Enkel tokens die Keycloak voor onze eigen app (client) uitgaf, worden aanvaard.
            OnTokenValidated = context =>
            {
                if (context.Principal?.FindFirst("azp")?.Value != clientId)
                {
                    context.Fail("Token is niet voor deze applicatie uitgegeven.");
                }
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();

// OpenFGA is de PDP: die beslist wie welk bericht mag lezen of verwijderen.
builder.Services.AddSingleton<Pdp>();

var app = builder.Build();

// Databank aanmaken. Geen voorbeeldberichten meer: de databank bevat enkel ciphertext.
// De databank kan iets later opstarten dan de app, dus we proberen een paar keer.
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<UnbreakableContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    for (var attempt = 1; attempt <= 30; attempt++)
    {
        try
        {
            context.Database.EnsureCreated();
            break;
        }
        catch (Exception ex) when (attempt < 30)
        {
            logger.LogWarning("Databank nog niet bereikbaar ({Error}), poging {Attempt}", ex.Message, attempt);
            Thread.Sleep(2000);
        }
    }

    // OpenFGA klaarzetten: store + autorisatiemodel. OpenFGA kan ook iets later opstarten.
    var pdp = scope.ServiceProvider.GetRequiredService<Pdp>();
    for (var attempt = 1; attempt <= 30; attempt++)
    {
        try
        {
            await pdp.InitializeAsync();
            break;
        }
        catch (Exception ex) when (attempt < 30)
        {
            logger.LogWarning("OpenFGA nog niet bereikbaar ({Error}), poging {Attempt}", ex.Message, attempt);
            Thread.Sleep(2000);
        }
    }

    // Berichten van voor OpenFGA hebben nog geen tuples: die schrijven we één keer bij (bestaande tuples worden genegeerd).
    foreach (var m in context.Messages.ToList())
    {
        await pdp.WriteMessageTuplesAsync(m.Id, m.Sender, m.Recipient);
    }
}

// Stack traces enkel tonen tijdens ontwikkeling, niet in productie.
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

// De SPA: index.html, JavaScript en CSS uit wwwroot.
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => "ok");

// De API. Wie je bent, komt uit het access token van Keycloak; zonder geldig token krijg je 401.
var api = app.MapGroup("/api").RequireAuthorization();

api.MapGet("/users", async (UnbreakableContext db) =>
{
    var senders = await db.Messages.Select(m => m.Sender).Distinct().ToListAsync();
    var recipients = await db.Messages.Select(m => m.Recipient).Distinct().ToListAsync();
    return Results.Ok(senders.Union(recipients).OrderBy(name => name).ToList());
});

api.MapGet("/messages", async (HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    // Welke berichten mag je lezen? Dat beslist de PDP (ListObjects), niet de API.
    var allowed = await pdp.ListMessagesAsync(user, "can_read");
    var inbox = db.Messages.Where(m => allowed.Contains(m.Id));

    var from = request.Query["from"].ToString();
    if (!string.IsNullOrEmpty(from))
    {
        inbox = inbox.Where(m => m.Sender == from);
    }

    return Results.Ok(await inbox.OrderByDescending(m => m.SentAt).ToListAsync());
});

api.MapGet("/messages/search", async (HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    // Zoeken in ciphertext heeft geen zin; enkel op afzender, met een geparametriseerde query (geen SQL-injectie).
    var q = request.Query["q"].ToString();
    var allowed = await pdp.ListMessagesAsync(user, "can_read");
    var messages = await db.Messages
        .Where(m => allowed.Contains(m.Id) && EF.Functions.ILike(m.Sender, "%" + q + "%"))
        .OrderByDescending(m => m.SentAt)
        .ToListAsync();
    return Results.Ok(messages);
});

api.MapGet("/messages/export", async (HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    var allowed = await pdp.ListMessagesAsync(user, "can_read");
    var messages = await db.Messages
        .Where(m => allowed.Contains(m.Id))
        .OrderBy(m => m.SentAt)
        .ToListAsync();

    return Results.Text(JsonConvert.SerializeObject(messages, Formatting.Indented), "application/json");
});

api.MapGet("/messages/{id:int}", async (int id, HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    // Eerst de PDP: mag deze gebruiker dit bericht lezen? Nee = 404, zodat je ook niet te weten komt of het bestaat.
    if (!await pdp.CheckAsync(user, "can_read", id))
    {
        return Results.NotFound();
    }

    var message = await db.Messages.FindAsync(id);
    return message == null ? Results.NotFound() : Results.Ok(message);
});

// Je verzonden berichten: de berichten waarop je can_delete hebt (= de afzender). Enkel om ze te kunnen verwijderen;
// de API geeft hier geen ciphertext of MAC mee, want enkel de ontvanger mag het bericht lezen.
api.MapGet("/messages/sent", async (HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    var allowed = await pdp.ListMessagesAsync(user, "can_delete");
    var sent = await db.Messages
        .Where(m => allowed.Contains(m.Id))
        .OrderByDescending(m => m.SentAt)
        .Select(m => new { m.Id, m.Recipient, m.KeyLine, m.SentAt })
        .ToListAsync();
    return Results.Ok(sent);
});

api.MapPost("/messages", async (NewMessage input, HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    // Alles valideren: enkel geldige ciphertext, lijnnummer en MAC worden opgeslagen.
    var errors = new List<ValidationResult>();
    if (!Validator.TryValidateObject(input, new ValidationContext(input), errors, true))
    {
        return Results.ValidationProblem(errors
            .GroupBy(e => e.MemberNames.FirstOrDefault() ?? "")
            .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()));
    }

    // Onderwerp en bericht delen één codeboeklijn van 40 tekens.
    if (input.Subject.Length + input.Body.Length > 40)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["Body"] = ["Onderwerp en bericht samen mogen maximaal 40 tekens zijn."]
        });
    }

    // Afzender komt van wie je bent, niet uit het verzoek (geen spoofing via de body).
    var message = new Message
    {
        Sender = user,
        Recipient = input.Recipient.ToLowerInvariant(), // Keycloak bewaart gebruikersnamen in kleine letters
        Subject = input.Subject,
        Body = input.Body,
        KeyLine = input.KeyLine,
        Mac = input.Mac,
        SentAt = DateTime.UtcNow
    };

    // Lijn al gebruikt tussen deze twee? Weigeren (hergebruik van de sleutel of replay).
    if (await db.Messages.AnyAsync(m => m.Sender == user && m.Recipient == message.Recipient && m.KeyLine == message.KeyLine))
    {
        return Results.Conflict("Deze codeboeklijn is al gebruikt.");
    }

    db.Messages.Add(message);
    await db.SaveChangesAsync();

    // Afzender en ontvanger als tuples naar de PDP. Lukt dat niet, dan halen we het bericht weer weg:
    // een bericht zonder tuples kan toch niemand lezen of verwijderen.
    try
    {
        await pdp.WriteMessageTuplesAsync(message.Id, message.Sender, message.Recipient);
    }
    catch
    {
        db.Messages.Remove(message);
        await db.SaveChangesAsync();
        throw;
    }

    return Results.Created($"/api/messages/{message.Id}", message);
});

api.MapDelete("/messages/{id:int}", async (int id, HttpRequest request, UnbreakableContext db, Pdp pdp) =>
{
    var user = CurrentUser(request);
    if (string.IsNullOrEmpty(user))
    {
        return Results.Unauthorized();
    }

    // Eerst de PDP: mag deze gebruiker dit bericht verwijderen?
    if (!await pdp.CheckAsync(user, "can_delete", id))
    {
        return Results.NotFound();
    }

    var message = await db.Messages.FindAsync(id);
    if (message == null)
    {
        return Results.NotFound();
    }

    db.Messages.Remove(message);
    await db.SaveChangesAsync();
    await pdp.DeleteMessageTuplesAsync(message.Id, message.Sender, message.Recipient);
    return Results.NoContent();
});

app.Run();

// De gebruikersnaam uit het gecontroleerde token van Keycloak, niet meer uit een header die de browser zelf kiest.
static string CurrentUser(HttpRequest request)
{
    return request.HttpContext.User.FindFirst("preferred_username")?.Value;
}

using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=shortener.db"));

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddFixedWindowLimiter("shorten-url", limiterOptions =>
    {
        limiterOptions.PermitLimit = 5;
        limiterOptions.Window = TimeSpan.FromMinutes(1);
        limiterOptions.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        limiterOptions.QueueLimit = 0;
    });
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "UrlShortener v1");
    });
}

app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseRateLimiter();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
}


app.MapPost("/api/urls", async Task<IResult> (
    CreateShortUrlRequest request,
    AppDbContext db,
    HttpContext http,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Url))
        return Results.BadRequest(new { message = "Url is required." });

    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        return Results.BadRequest(new { message = "Invalid URL." });

    if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        return Results.BadRequest(new { message = "Only http/https URLs are allowed." });

    string code;
    do
    {
        code = ShortCodeGenerator.Generate(7);
    }
    while (await db.ShortUrls.AnyAsync(x => x.Code == code, cancellationToken));

    var entity = new ShortUrl
    {
        OriginalUrl = request.Url,
        Code = code,
        CreatedAtUtc = DateTime.UtcNow,
        ClickCount = 0
    };

    db.ShortUrls.Add(entity);
    await db.SaveChangesAsync(cancellationToken);

    var shortUrl = $"{http.Request.Scheme}://{http.Request.Host}/{entity.Code}";

    return Results.Ok(new
    {
        shortUrl
    });
})
.RequireRateLimiting("shorten-url");

app.MapGet("/{code}", async Task<IResult> (
    string code,
    AppDbContext db,
    CancellationToken cancellationToken) =>
{
    var entity = await db.ShortUrls
        .FirstOrDefaultAsync(x => x.Code == code, cancellationToken);

    if (entity is null)
        return Results.NotFound(new { message = "Short URL not found." });

    entity.ClickCount++;
    await db.SaveChangesAsync(cancellationToken);

    return Results.Redirect(entity.OriginalUrl);
})
.ExcludeFromDescription();

app.Run();

public sealed class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        _logger.LogError(exception, "Unhandled exception. TraceId: {TraceId}", httpContext.TraceIdentifier);

        var problem = new ProblemDetails
        {
            Title = "Server error",
            Status = StatusCodes.Status500InternalServerError,
            Detail = "An unexpected error occurred.",
            Instance = httpContext.Request.Path
        };

        problem.Extensions["traceId"] = httpContext.TraceIdentifier;

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);

        return true;
    }
}

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<ShortUrl> ShortUrls => Set<ShortUrl>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ShortUrl>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OriginalUrl).IsRequired().HasMaxLength(2048);
            entity.Property(x => x.Code).IsRequired().HasMaxLength(20);
            entity.HasIndex(x => x.Code).IsUnique();
        });
    }
}

public class ShortUrl
{
    public int Id { get; set; }
    public string OriginalUrl { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public int ClickCount { get; set; }
}

public class CreateShortUrlRequest
{
    public string Url { get; set; } = string.Empty;
}

public static class ShortCodeGenerator
{
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    public static string Generate(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        var sb = new StringBuilder(length);

        foreach (var b in bytes)
        {
            sb.Append(Alphabet[b % Alphabet.Length]);
        }

        return sb.ToString();
    }
}
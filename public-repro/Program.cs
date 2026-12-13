// Repro: the ASP.NET Core 11 docs async-validation sample (UniqueEmailAttribute + RegistrationModel)
// with its "hypothetical IUserService" implemented as an ordinary scoped EF Core service.
// POST two RegistrationModel items -> HTTP 500 "A second operation was started on this context instance".
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? "Host=localhost;Port=5432;Database=asyncval_repro;Username=postgres;Password=postgres";

builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString)); // normal scoped DbContext
builder.Services.AddScoped<IUserService, UserService>();                         // normal scoped service
builder.Services.AddValidation();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
}

app.MapPost("/register", (List<RegistrationModel> users) => Results.Ok(new { registered = users.Count }));

app.Run("http://localhost:5080");

// ---------------------------------------------------------------------------------------------
// The part the docs leave hypothetical: IUserService, implemented with the request-scoped DbContext.
// ---------------------------------------------------------------------------------------------

public interface IUserService
{
    Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken);
}

public sealed class UserService(AppDbContext db) : IUserService
{
    public Task<bool> IsEmailExistsAsync(string email, CancellationToken cancellationToken) =>
        db.Users.AnyAsync(u => u.Email == email, cancellationToken);
}

public sealed class User
{
    public int Id { get; set; }
    public string Email { get; set; } = string.Empty;
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<User>().HasData(new User { Id = 1, Email = "taken@example.com" });
}

// ---------------------------------------------------------------------------------------------
// VERBATIM from https://github.com/dotnet/AspNetCore.Docs/blob/794256e640105223e1c3bf2667117b825627763a/aspnetcore/fundamentals/validation.md
// ("Asynchronous validation support", first C# example). Its two using directives are at the top of this file.
// ---------------------------------------------------------------------------------------------

public sealed class UniqueEmailAttribute : AsyncValidationAttribute
{
    public UniqueEmailAttribute()
    {
        ErrorMessage = "Email is already registered.";
    }

    protected override async Task<ValidationResult?> IsValidAsync(
        object? value,
        ValidationContext validationContext,
        CancellationToken cancellationToken)
    {
        if (value is not string email || string.IsNullOrWhiteSpace(email))
        {
            return ValidationResult.Success;
        }

        var userService =
            validationContext.GetRequiredService<IUserService>();

        return await userService.IsEmailExistsAsync(
            email, cancellationToken)
                ? new ValidationResult(
                    FormatErrorMessage(validationContext.DisplayName),
                    [validationContext.MemberName!])
                : ValidationResult.Success;
    }

    protected override ValidationResult? IsValid(
        object? value, ValidationContext validationContext)
    {
        throw new InvalidOperationException(
            "Synchronous validation isn't supported.");
    }
}

public class RegistrationModel
{
    [Required, EmailAddress, UniqueEmail]
    public string Email { get; set; } = string.Empty;
}

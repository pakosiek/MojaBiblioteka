using Inzynierka;
using Inzynierka.Data;
using Inzynierka.DataSeed;
using Inzynierka.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using Inzynierka.Services;
using System.Globalization;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Authentication;

// W środowisku hostingu wymusza odpytywanie plików zamiast korzystania z limitowanych powiadomień systemowych.
Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");

var builder = WebApplication.CreateBuilder(args);

// Pobiera połączenie z bazy ze zmiennej środowiskowej albo z lokalnej konfiguracji aplikacji.
var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                       ?? builder.Configuration.GetConnectionString("DefaultConnection");

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddDatabaseDeveloperPageExceptionFilter();

// Rejestruje obsługę kont, ról oraz polskie komunikaty walidacyjne Identity.
builder.Services.AddDefaultIdentity<ApplicationUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = true;
})
.AddRoles<IdentityRole>()
.AddErrorDescriber<PolishIdentityErrorDescriber>()
.AddEntityFrameworkStores<ApplicationDbContext>();

builder.Services.AddControllersWithViews();
builder.Services.AddRazorPages();

// Rejestruje usługi aplikacyjne używane przez kontrolery i widoki.
builder.Services.AddTransient<IEmailSender, EmailSender>();
builder.Services.AddSingleton<MagazynZdjecCloudinary>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IndeksWyszukiwaniaPostaci>();

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var culture = new CultureInfo("pl-PL");

    options.DefaultRequestCulture = new RequestCulture(culture);
    options.SupportedCultures = new[] { culture };
    options.SupportedUICultures = new[] { culture };
});

var app = builder.Build();


app.UseRequestLocalization();

// Konfiguruje obsługę błędów zależnie od środowiska uruchomieniowego.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

// Uwierzytelnia użytkownika przed sprawdzeniem jego uprawnień.
app.UseAuthentication();
// Wylogowuje zablokowane konto i kieruje użytkownika do strony logowania.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isStaticAsset = path.StartsWithSegments("/lib")
        || path.StartsWithSegments("/css")
        || path.StartsWithSegments("/js")
        || path.StartsWithSegments("/images")
        || path.StartsWithSegments("/favicon.ico");

    if (!isStaticAsset && context.User.Identity?.IsAuthenticated == true)
    {
        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.GetUserAsync(context.User);
        if (user?.CzyZablokowany == true)
        {
            await context.SignOutAsync(IdentityConstants.ApplicationScheme);
            context.Response.Redirect("/Identity/Account/Login?zablokowane=true");
            return;
        }
    }

    await next();
});
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.MapRazorPages()
   .WithStaticAssets();

// Aktualizuje schemat bazy, tworzy wymagane role oraz konto systemowe na potrzeby danych demo.
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

    await dbContext.Database.MigrateAsync();

    string[] roleNames = { "Admin", "User" };
    foreach (var roleName in roleNames)
    {
        if (!await roleManager.RoleExistsAsync(roleName))
        {
            await roleManager.CreateAsync(new IdentityRole(roleName));
        }
    }

    // Jeśli baza jest całkowicie pusta, tworzy konto techniczne, aby DataSeeder mógł przypisać do niego zasoby.
    if (!await userManager.Users.AnyAsync())
    {
        var adminEmail = builder.Configuration["AdminSeed:Email"];
        var adminPassword = builder.Configuration["AdminSeed:Password"];

        if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            var adminUser = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true,
                Pseudonim = "Administrator"
            };

            var result = await userManager.CreateAsync(adminUser, adminPassword);
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(adminUser, "Admin");
            }
            else
            {
                var errors = string.Join("; ", result.Errors.Select(error => error.Description));
                throw new InvalidOperationException($"Nie udało się utworzyć konta administratora startowego: {errors}");
            }
        }
    }
}

// Uzupełnia słownik kategorii, podstawowe cechy oraz dane demonstracyjne.
await DataSeeder.InitializeAsync(app.Services);

app.Run();

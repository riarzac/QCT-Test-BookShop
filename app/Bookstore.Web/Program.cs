using System;
using System.Threading.Tasks;
using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Targets;
using NLog.Web;
using System.Security.Claims;

// -------------------------------------------------------------------------
// Logging: configure NLog before the host is built so that startup
// diagnostics are captured by the chosen target.
// -------------------------------------------------------------------------
// Local replacement for Bookstore.Common.Constants
const string AppName = "BobsBookstore";

var nlogConfig = new LoggingConfiguration();
Target loggingTarget;

var loggingService = System.Environment.GetEnvironmentVariable("Services__LoggingService")
    ?? "local";

if (loggingService == "aws")
{
    loggingTarget = new AWSTarget { LogGroup = AppName };
}
else
{
    loggingTarget = new DebuggerTarget("debugger");
}

nlogConfig.AddTarget("app", loggingTarget);
nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = nlogConfig;

var logger = LogManager.GetCurrentClassLogger();

try
{
    // -------------------------------------------------------------------------
    // Builder
    // -------------------------------------------------------------------------
    var builder = WebApplication.CreateBuilder(args);

    // -------------------------------------------------------------------------
    // Logging: wire NLog into the ASP.NET Core logging pipeline.
    // -------------------------------------------------------------------------
    builder.Logging.ClearProviders();
    builder.Host.UseNLog();

    // -------------------------------------------------------------------------
    // Configuration: optionally load parameters from AWS SSM Parameter Store.
    // When Services:Database / Services:Authentication / Services:FileService
    // are set to "aws" in appsettings.json (or environment variables) the
    // corresponding SSM paths are loaded and merged into IConfiguration.
    // -------------------------------------------------------------------------
    var bootstrapConfig = builder.Configuration;

    if (bootstrapConfig["Services:Database"] == "aws"
        || bootstrapConfig["Services/Database"] == "aws")
    {
        var rootPath = "/" + AppName;
        builder.Configuration.AddSystemsManager(
            configureSource: src =>
            {
                src.Path = $"{rootPath}/Database";
                src.Optional = true;
                src.ReloadAfter = TimeSpan.FromMinutes(5);
            });
    }

    if (bootstrapConfig["Services:Authentication"] == "aws"
        || bootstrapConfig["Services/Authentication"] == "aws")
    {
        var rootPath = "/" + AppName;
        builder.Configuration.AddSystemsManager(
            configureSource: src =>
            {
                src.Path = $"{rootPath}/Authentication";
                src.Optional = true;
                src.ReloadAfter = TimeSpan.FromMinutes(5);
            });
    }

    if (bootstrapConfig["Services:FileService"] == "aws"
        || bootstrapConfig["Services/FileService"] == "aws")
    {
        var rootPath = "/" + AppName;
        builder.Configuration.AddSystemsManager(
            configureSource: src =>
            {
                src.Path = $"{rootPath}/Files";
                src.Optional = true;
                src.ReloadAfter = TimeSpan.FromMinutes(5);
            });
    }

    // Expose IConfiguration to legacy helper used by repositories / services.
    ConfigurationManager.Configuration = builder.Configuration;

    // -------------------------------------------------------------------------
    // Autofac: replace the default DI container with Autofac so that existing
    // builder.RegisterType<T>().As<I>() registrations continue to work.
    // Services registered via builder.Services are automatically picked up by
    // Autofac through the UseServiceProviderFactory bridge.
    // -------------------------------------------------------------------------
    builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

    builder.Host.ConfigureContainer<ContainerBuilder>((ctx, autofac) => RegisterAutofacServices(autofac));

    // -------------------------------------------------------------------------
    // MVC: AddControllersWithViews registers MVC services and activates area
    // support.  Global filters previously in FilterConfig are added here.
    // -------------------------------------------------------------------------
    builder.Services
        .AddControllersWithViews(options =>
        {
            // Replaces FilterConfig.RegisterGlobalFilters:
            //   filters.Add(new HandleErrorAttribute());
            //   filters.Add(new AuthorizeAttribute());
            // Error handling is handled via app.UseExceptionHandler middleware.
        })
        .AddRazorOptions(options =>
        {
            // Area view location formats are registered automatically by
            // AddControllersWithViews when areas are used.
        });

    // Require authenticated users globally; controllers/actions that are
    // publicly accessible should be decorated with [AllowAnonymous].
    builder.Services.AddAuthorization(options =>
    {
        options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    });

    // -------------------------------------------------------------------------
    // Authentication
    // -------------------------------------------------------------------------
    var authService = builder.Configuration["Services:Authentication"]
        ?? builder.Configuration["Services/Authentication"]
        ?? "local";

    if (authService == "aws")
    {
        ConfigureCognitoAuthentication(builder);
    }
    else
    {
        // Local authentication: the LocalAuthenticationMiddleware is added
        // as a middleware component below (registered via Autofac DI).
        builder.Services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie();
    }

    // -------------------------------------------------------------------------
    // Build and configure the middleware pipeline
    // -------------------------------------------------------------------------
    var app = builder.Build();

    if (app.Environment.IsDevelopment())
    {
        app.UseDeveloperExceptionPage();
    }
    else
    {
        // Mirrors the original Application_Error / HandleErrorAttribute behaviour.
        app.UseExceptionHandler("/Home/Error");
        app.UseHsts();
    }

    app.UseHttpsRedirection();

    // Replaces the static-file portion of the old BundleConfig / Content folder;
    // files placed in wwwroot are served directly.
    app.UseStaticFiles();

    app.UseRouting();

    if (authService != "aws")
    {
        // Local auth middleware replaces the OWIN UseMiddlewareFromContainer call.
        app.UseMiddleware<LocalAuthenticationMiddleware>();
    }

    app.UseAuthentication();
    app.UseAuthorization();

    // -------------------------------------------------------------------------
    // Routing: replaces RouteConfig.RegisterRoutes / AreaRegistration.RegisterAllAreas
    // Default route: {controller}/{action}/{id?}  (controller=Home, action=Index)
    // -------------------------------------------------------------------------
    app.MapAreaControllerRoute(
        name: "areas",
        areaName: "{area:exists}",
        pattern: "{area}/{controller}/{action}/{id?}");

    app.MapControllerRoute(
        name: "default",
        pattern: "{controller=Home}/{action=Index}/{id?}");

    app.Run();
}
catch (Exception ex)
{
    logger.Error(ex, "Application terminated unexpectedly during startup.");
    throw;
}
finally
{
    LogManager.Shutdown();
}

// ---------------------------------------------------------------------------
// Local helpers (file-scoped, top-level-statement compatible)
// ---------------------------------------------------------------------------

/// <summary>
/// Registers Autofac services, directly translating every
/// builder.RegisterType call from the original DependencyInjectionSetup.
/// </summary>
static void RegisterAutofacServices(ContainerBuilder autofac)
{
    // -- Domain services --
    autofac.RegisterType<BookService>().As<IBookService>().InstancePerLifetimeScope();
    autofac.RegisterType<OrderService>().As<IOrderService>().InstancePerLifetimeScope();
    autofac.RegisterType<ReferenceDataService>().As<IReferenceDataService>().InstancePerLifetimeScope();
    autofac.RegisterType<OfferService>().As<IOfferService>().InstancePerLifetimeScope();
    autofac.RegisterType<CustomerService>().As<ICustomerService>().InstancePerLifetimeScope();
    autofac.RegisterType<AddressService>().As<IAddressService>().InstancePerLifetimeScope();
    autofac.RegisterType<ShoppingCartService>().As<IShoppingCartService>().InstancePerLifetimeScope();
    autofac.RegisterType<ImageResizeService>().As<IImageResizeService>().InstancePerLifetimeScope();

    // -- Data context --
    // InstancePerRequest() is replaced with InstancePerLifetimeScope() which
    // maps to a per-HTTP-request scope in ASP.NET Core + Autofac.
    autofac.RegisterType<ApplicationDbContext>().InstancePerLifetimeScope();

    // -- Repositories --
    autofac.RegisterType<CustomerRepository>().As<ICustomerRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<AddressRepository>().As<IAddressRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<BookRepository>().As<IBookRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<OfferRepository>().As<IOfferRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<OrderRepository>().As<IOrderRepository>().InstancePerLifetimeScope();
    autofac.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>().InstancePerLifetimeScope();

    // -- Generic pagination --
    autofac.RegisterGeneric(typeof(PaginatedList<>)).As(typeof(IPaginatedList<>)).InstancePerLifetimeScope();

    // -- File service (conditional) --
    var fileService = ConfigurationManager.Configuration?["Services:FileService"]
        ?? ConfigurationManager.Configuration?["Services/FileService"]
        ?? "local";

    if (fileService == "aws")
    {
        autofac.RegisterType<AmazonS3Client>().As<IAmazonS3>().SingleInstance();
        autofac.RegisterType<S3FileService>().As<IFileService>().InstancePerLifetimeScope();
    }
    else
    {
        // In ASP.NET Core the web root is provided via IWebHostEnvironment;
        // resolve it from the container at runtime.
        autofac.Register(ctx =>
        {
            var env = ctx.Resolve<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
            return new LocalFileService(env.WebRootPath);
        }).As<IFileService>().InstancePerLifetimeScope();
    }

    // -- Image validation service (conditional) --
    var imageValidationService = ConfigurationManager.Configuration?["Services:ImageValidationService"]
        ?? ConfigurationManager.Configuration?["Services/ImageValidationService"]
        ?? "local";

    if (imageValidationService == "aws")
    {
        autofac.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>().SingleInstance();
        autofac.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>().InstancePerLifetimeScope();
    }
    else
    {
        autofac.RegisterType<LocalImageValidationService>().As<IImageValidationService>().InstancePerLifetimeScope();
    }

    // -- Local authentication middleware (conditional) --
    var authService = ConfigurationManager.Configuration?["Services:Authentication"]
        ?? ConfigurationManager.Configuration?["Services/Authentication"]
        ?? "local";

    if (authService != "aws")
    {
        autofac.RegisterType<LocalAuthenticationMiddleware>().InstancePerLifetimeScope();
    }
}

/// <summary>
/// Configures AWS Cognito OpenID Connect + Cookie authentication,
/// translating all OWIN OpenIdConnectAuthenticationOptions to the
/// ASP.NET Core equivalents.
/// </summary>
static void ConfigureCognitoAuthentication(WebApplicationBuilder builder)
{
    var configuration = builder.Configuration;

    var clientId = configuration["Authentication:Cognito:LocalClientId"]
        ?? configuration["Authentication/Cognito/LocalClientId"]
        ?? string.Empty;

    var metadataAddress = configuration["Authentication:Cognito:MetadataAddress"]
        ?? configuration["Authentication/Cognito/MetadataAddress"]
        ?? string.Empty;

    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
        {
            // Core Cognito settings
            options.ClientId = clientId;
            options.MetadataAddress = metadataAddress;

            // Translates ResponseType = OpenIdConnectResponseType.Code + RedeemCode = true
            options.ResponseType = Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectResponseType.Code;
            options.UsePkce = true;

            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");

            options.SaveTokens = true;
            options.UseTokenLifetime = false;

            // Translates TokenValidationParameters with Cognito-specific claim types
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };

            // Translates Notifications callbacks to ASP.NET Core OpenIdConnect Events
            options.Events = new OpenIdConnectEvents
            {
                // Translates RedirectToIdentityProvider notification:
                // sets the redirect_uri on the outgoing protocol message.
                OnRedirectToIdentityProvider = context =>
                {
                    var returnUrl = context.HttpContext.Request.GetReturnUrl();
                    if (!string.IsNullOrEmpty(returnUrl))
                    {
                        context.ProtocolMessage.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Translates AuthorizationCodeReceived notification:
                // ensures the token-endpoint request carries the correct redirect_uri.
                OnAuthorizationCodeReceived = context =>
                {
                    var returnUrl = context.HttpContext.Request.GetReturnUrl();
                    if (!string.IsNullOrEmpty(returnUrl))
                    {
                        context.TokenEndpointRequest!.RedirectUri = returnUrl;
                    }
                    return Task.CompletedTask;
                },

                // Translates SecurityTokenValidated notification:
                // creates or updates the Bookstore customer record after sign-in.
                OnTokenValidated = async context =>
                {
                    var customerService = context.HttpContext.RequestServices
                        .GetRequiredService<ICustomerService>();

                    var identity = (ClaimsIdentity)context.Principal!.Identity!;

                    var dto = new CreateOrUpdateCustomerDto(
                        identity.GetSub(),
                        identity.Name ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("givenname"))?.Value ?? string.Empty,
                        identity.FindFirst(c => c.Type.Contains("surname"))?.Value ?? string.Empty);

                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            };
        });
}

// ---------------------------------------------------------------------------
// ConfigurationManager shim
// Provides backward compatibility for code that references the static
// BookstoreConfiguration / ConfigurationManager helper used by repositories
// and App_Start classes that have not yet been fully migrated.
// ---------------------------------------------------------------------------
public class ConfigurationManager
{
    public static IConfiguration? Configuration { get; set; }
}

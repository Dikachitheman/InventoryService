using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using InventoryService.Model;
using Services;
using Shared.Events;
using Amazon.SQS;
using Amazon;
using Amazon.Runtime;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token",
        Name = "Authorization",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });
    
    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

// Database configuration - use environment variable for production
var connectionString = builder.Configuration.GetConnectionString("InventoryDB") 
    ?? "Server=ACER\\SQLEXPRESS;Database=InventoryDB;Trusted_Connection=True;TrustServerCertificate=True";

builder.Services.AddDbContext<InventoryContext>(options =>
     options.UseSqlServer(connectionString)
           .EnableSensitiveDataLogging(builder.Environment.IsDevelopment())
           .EnableDetailedErrors(builder.Environment.IsDevelopment()));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "yourissuer",
            ValidAudience = builder.Configuration["Jwt:Audience"] ?? "youraudience",
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(builder.Configuration["Jwt:SecretKey"] ?? "supersecretkeyatleast32charslong"))
        };
    });

builder.Services.AddAuthorization();

// Configure AWS SQS Client with IAM support
builder.Services.AddSingleton<IAmazonSQS>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<Program>>();
    
    var awsRegion = configuration["AWS:Region"] ?? "us-east-1";
    var config = new AmazonSQSConfig 
    { 
        RegionEndpoint = RegionEndpoint.GetBySystemName(awsRegion)
    };
    
    if (builder.Environment.IsDevelopment())
    {
        // Local development: Uses AWS CLI credentials from ~/.aws/credentials
        // The SDK automatically uses credentials in this order:
        // 1. Environment variables (AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY)
        // 2. AWS credentials file (~/.aws/credentials) from 'aws configure'
        // 3. ECS container credentials
        // 4. EC2 instance profile
        logger.LogInformation("🔧 Using AWS CLI credentials from ~/.aws/credentials in region {Region}", awsRegion);
        return new AmazonSQSClient(config);
    }
    
    // Production: Uses IAM Role attached to ECS Task or EC2 Instance
    // No credentials needed - AWS SDK automatically uses the role
    logger.LogInformation("☁️ Using IAM Role credentials for production in region {Region}", awsRegion);
    return new AmazonSQSClient(config);
});

builder.Services.AddSingleton<AWSSQSService>(sp =>
{
    var sqsClient = sp.GetRequiredService<IAmazonSQS>();
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<AWSSQSService>>();
    
    var sqsService = new AWSSQSService(sqsClient);
    
    // Get queue names from configuration
    var orderCreatedQueue = configuration["AWS:SQS:OrderCreatedQueue"] ?? "order-created";
    var inventoryUpdatedQueue = configuration["AWS:SQS:InventoryUpdatedQueue"] ?? "inventory-updated";
    
    _ = Task.Run(async () =>
    {
        try
        {
            await sqsService.CreateQueueAsync(orderCreatedQueue);
            await sqsService.CreateQueueAsync(inventoryUpdatedQueue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create SQS queues");
        }
    });
    
    return sqsService;
});

var app = builder.Build();

// Only add localhost URL in development
if (app.Environment.IsDevelopment())
{
    app.Urls.Add("http://localhost:5003");
}

app.UseSwagger();
app.UseSwaggerUI();

app.UseAuthentication();
app.UseAuthorization();

using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<InventoryContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    
    try
    {
        context.Database.EnsureCreated();
        logger.LogInformation("Database initialized successfully");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to initialize database");
    }
}

var sqsService = app.Services.GetRequiredService<AWSSQSService>();
var scopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var configuration = app.Services.GetRequiredService<IConfiguration>();

var orderCreatedQueue = configuration["AWS:SQS:OrderCreatedQueue"] ?? "order-created";
var inventoryUpdatedQueue = configuration["AWS:SQS:InventoryUpdatedQueue"] ?? "inventory-updated";

_ = sqsService.ConsumeMessagesAsync<OrderCreatedEvent>(orderCreatedQueue, async (evt) =>
{
    Console.WriteLine($"📥 Received OrderCreated event: Order #{evt.OrderId} - {evt.Product} x{evt.Quantity}");
    
    using var scope = scopeFactory.CreateScope();
    var context = scope.ServiceProvider.GetRequiredService<InventoryContext>();
    
    var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == evt.Product);
    
    if (product != null)
    {
        if (product.Stock >= evt.Quantity)
        {
            product.Stock -= evt.Quantity;
            await context.SaveChangesAsync();
            
            Console.WriteLine($"✅ Inventory updated: {evt.Product} - Decreased by {evt.Quantity}. New stock: {product.Stock}");
            
            var inventoryUpdatedEvent = new InventoryUpdatedEvent
            {
                Product = evt.Product,
                NewStock = product.Stock,
                QuantityChanged = -evt.Quantity,
                UpdatedAt = DateTime.UtcNow
            };
            
            await sqsService.PublishMessageAsync(inventoryUpdatedQueue, inventoryUpdatedEvent);
            Console.WriteLine($"📤 Published InventoryUpdated event for {evt.Product}");
        }
        else
        {
            Console.WriteLine($"❌ Insufficient stock for {evt.Product}. Available: {product.Stock}, Requested: {evt.Quantity}");
        }
    }
    else
    {
        Console.WriteLine($"❌ Product not found: {evt.Product}");
    }
}, lifetime.ApplicationStopping);

app.MapGet("/inventory", async (InventoryContext context) =>
{
    return await context.Products.ToListAsync();
}).RequireAuthorization();

app.MapGet("/inventory/{productName}", async (string productName, InventoryContext context) =>
{
    var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == productName);
    return product is not null ? Results.Ok(product) : Results.NotFound();
}).RequireAuthorization();

app.MapPost("/inventory", async (Product product, InventoryContext context) =>
{
    context.Products.Add(product);
    await context.SaveChangesAsync();
    return Results.Created($"/inventory/{product.ProductName}", product);
}).RequireAuthorization();

app.MapPut("/inventory/{productName}/decrease", async (string productName, int quantity, InventoryContext context) =>
{
    var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == productName);
    if (product is null) return Results.NotFound();
    
    if (product.Stock < quantity) return Results.BadRequest("Insufficient stock");
    
    product.Stock -= quantity;
    await context.SaveChangesAsync();
    return Results.Ok(product);
}).RequireAuthorization();

// Health check endpoint for ECS/ALB
app.MapGet("/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow }));

app.Run();
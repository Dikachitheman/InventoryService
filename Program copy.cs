// using Microsoft.AspNetCore.Builder;
// using Microsoft.EntityFrameworkCore;
// using Microsoft.Extensions.DependencyInjection;
// using Microsoft.AspNetCore.Authentication.JwtBearer;
// using Microsoft.IdentityModel.Tokens;
// using System.Text;
// using InventoryService.Model;
// using Services;
// using Shared.Events;

// var builder = WebApplication.CreateBuilder(args);

// builder.Services.AddEndpointsApiExplorer();
// builder.Services.AddSwaggerGen(c =>
// {
//     c.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
//     {
//         Description = "JWT Authorization header using the Bearer scheme. Enter 'Bearer' [space] and then your token",
//         Name = "Authorization",
//         In = Microsoft.OpenApi.Models.ParameterLocation.Header,
//         Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey,
//         Scheme = "Bearer"
//     });
    
//     c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
//     {
//         {
//             new Microsoft.OpenApi.Models.OpenApiSecurityScheme
//             {
//                 Reference = new Microsoft.OpenApi.Models.OpenApiReference
//                 {
//                     Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
//                     Id = "Bearer"
//                 }
//             },
//             Array.Empty<string>()
//         }
//     });
// });

// builder.Services.AddDbContext<InventoryContext>(options =>
//      options.UseSqlServer("Server=ACER\\SQLEXPRESS;Database=InventoryDB;Trusted_Connection=True;TrustServerCertificate=True"));

// builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//     .AddJwtBearer(options =>
//     {
//         options.TokenValidationParameters = new TokenValidationParameters
//         {
//             ValidateIssuer = true,
//             ValidateAudience = true,
//             ValidateLifetime = true,
//             ValidateIssuerSigningKey = true,
//             ValidIssuer = "yourissuer",
//             ValidAudience = "youraudience",
//             IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("supersecretkeyatleast32charslong"))
//         };
//     });

// builder.Services.AddAuthorization();

// builder.Services.AddSingleton<RabbitMQService>(sp => 
// {
//     var rabbitMQ = new RabbitMQService("localhost");
//     rabbitMQ.DeclareQueue("order-created");
//     rabbitMQ.DeclareQueue("inventory-updated");
//     return rabbitMQ;
// });

// var app = builder.Build();

// app.Urls.Add("http://localhost:5003");

// app.UseSwagger();
// app.UseSwaggerUI();

// app.UseAuthentication();
// app.UseAuthorization();

// using (var scope = app.Services.CreateScope())
// {
//     var context = scope.ServiceProvider.GetRequiredService<InventoryContext>();
//     context.Database.EnsureCreated();
// }

// var rabbitMQService = app.Services.GetRequiredService<RabbitMQService>();
// var scopeFactory = app.Services.GetRequiredService<IServiceScopeFactory>();

// rabbitMQService.ConsumeMessages<OrderCreatedEvent>("order-created", async (evt) =>
// {
//     Console.WriteLine($"📥 Received OrderCreated event: Order #{evt.OrderId} - {evt.Product} x{evt.Quantity}");
    
//     using var scope = scopeFactory.CreateScope();
//     var context = scope.ServiceProvider.GetRequiredService<InventoryContext>();
    
//     var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == evt.Product);
    
//     if (product != null)
//     {
//         if (product.Stock >= evt.Quantity)
//         {
//             product.Stock -= evt.Quantity;
//             await context.SaveChangesAsync();
            
//             Console.WriteLine($"✅ Inventory updated: {evt.Product} - Decreased by {evt.Quantity}. New stock: {product.Stock}");
            
//             var inventoryUpdatedEvent = new InventoryUpdatedEvent
//             {
//                 Product = evt.Product,
//                 NewStock = product.Stock,
//                 QuantityChanged = -evt.Quantity,
//                 UpdatedAt = DateTime.UtcNow
//             };
            
//             rabbitMQService.PublishMessage("inventory-updated", inventoryUpdatedEvent);
//             Console.WriteLine($"📤 Published InventoryUpdated event for {evt.Product}");
//         }
//         else
//         {
//             Console.WriteLine($"❌ Insufficient stock for {evt.Product}. Available: {product.Stock}, Requested: {evt.Quantity}");
//         }
//     }
//     else
//     {
//         Console.WriteLine($"❌ Product not found: {evt.Product}");
//     }
// });

// app.MapGet("/inventory", async (InventoryContext context) =>
// {
//     return await context.Products.ToListAsync();
// }).RequireAuthorization();

// app.MapGet("/inventory/{productName}", async (string productName, InventoryContext context) =>
// {
//     var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == productName);
//     return product is not null ? Results.Ok(product) : Results.NotFound();
// }).RequireAuthorization();

// app.MapPost("/inventory", async (Product product, InventoryContext context) =>
// {
//     context.Products.Add(product);
//     await context.SaveChangesAsync();
//     return Results.Created($"/inventory/{product.ProductName}", product);
// }).RequireAuthorization();

// app.MapPut("/inventory/{productName}/decrease", async (string productName, int quantity, InventoryContext context) =>
// {
//     var product = await context.Products.FirstOrDefaultAsync(p => p.ProductName == productName);
//     if (product is null) return Results.NotFound();
    
//     if (product.Stock < quantity) return Results.BadRequest("Insufficient stock");
    
//     product.Stock -= quantity;
//     await context.SaveChangesAsync();
//     return Results.Ok(product);
// }).RequireAuthorization();

// app.Run();
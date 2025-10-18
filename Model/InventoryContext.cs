using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;

namespace InventoryService.Model
{
    public class InventoryContext : DbContext
    {
        public DbSet<Product> Products { get; set; } = null!;

        public InventoryContext(DbContextOptions<InventoryContext> options) : base(options)
        {
        }
    }
}
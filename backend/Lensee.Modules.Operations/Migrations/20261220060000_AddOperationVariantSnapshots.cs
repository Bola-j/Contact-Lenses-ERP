using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261220060000_AddOperationVariantSnapshots")]
public sealed class AddOperationVariantSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE operations.operation_lines
                ADD COLUMN product_id_snapshot uuid,
                ADD COLUMN product_type_snapshot varchar(50),
                ADD COLUMN color_name_snapshot varchar(100),
                ADD COLUMN power_sign_snapshot varchar(5),
                ADD COLUMN power_value_snapshot numeric(8,2),
                ADD COLUMN size_snapshot varchar(100);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE operations.operation_lines
                DROP COLUMN product_id_snapshot,
                DROP COLUMN product_type_snapshot,
                DROP COLUMN color_name_snapshot,
                DROP COLUMN power_sign_snapshot,
                DROP COLUMN power_value_snapshot,
                DROP COLUMN size_snapshot;
            """);
    }
}

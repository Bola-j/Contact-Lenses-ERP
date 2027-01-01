using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261227090000_AddCodChargeDisposition")]
public sealed class AddCodChargeDisposition : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("ALTER TABLE operations.operation_logs ADD COLUMN cod_charge_disposition varchar(30);");
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("ALTER TABLE operations.operation_logs DROP COLUMN cod_charge_disposition;");
}

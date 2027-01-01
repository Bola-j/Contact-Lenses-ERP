using Lensee.Modules.Finance.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lensee.Modules.Finance.Migrations;

[DbContext(typeof(FinanceDbContext))]
[Migration("20261212120000_AllowEmptyCLevelWithdrawalReason")]
public sealed class AllowEmptyCLevelWithdrawalReason : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "chk_c_level_withdrawal_reason",
            schema: "finance",
            table: "c_level_withdrawals");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddCheckConstraint(
            name: "chk_c_level_withdrawal_reason",
            schema: "finance",
            table: "c_level_withdrawals",
            sql: "length(trim(reason)) > 0");
    }
}

using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261215210000_TracePieceReturnsFromSealedSales")]
public sealed class TracePieceReturnsFromSealedSales : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A sale issued in packs has a batch but never had an opened piece lot.
        // Check the source across tables before accepting that specific exception.
        migrationBuilder.Sql("""
            CREATE FUNCTION operations.check_sealed_sale_piece_source()
            RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM operations.operation_lines source
                    JOIN operations.operation_logs sale ON sale.id = source.operation_id
                    JOIN inventory.inventory_batches batch ON batch.id = NEW.source_batch_id
                    WHERE source.id = NEW.source_operation_line_id
                      AND source.operation_id = NEW.source_operation_id
                      AND sale.operation_type IN ('WholesaleSale', 'RetailSale')
                      AND source.entry_mode = 'Packs'
                      AND source.sku_id = NEW.sku_id AND batch.sku_id = NEW.sku_id
                      AND (NEW.expiry_date IS NULL OR batch.expiry_date = NEW.expiry_date)
                ) THEN
                    RAISE EXCEPTION 'Returning pieces without an opened lot requires a matching pack sale and batch'
                        USING ERRCODE = '23514', CONSTRAINT = 'chk_operation_source_allocation_piece_lot';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER check_sealed_sale_piece_source
                BEFORE INSERT OR UPDATE ON operations.operation_line_source_allocations
                FOR EACH ROW WHEN (NEW.entry_mode = 'Pieces' AND NEW.source_opened_piece_lot_id IS NULL)
                EXECUTE FUNCTION operations.check_sealed_sale_piece_source();
            ALTER TABLE operations.operation_line_source_allocations
                DROP CONSTRAINT chk_operation_source_allocation_piece_lot,
                ADD CONSTRAINT chk_operation_source_allocation_piece_lot
                CHECK (entry_mode = 'Packs' OR source_opened_piece_lot_id IS NOT NULL OR source_batch_id IS NOT NULL);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // PostgreSQL refuses rollback if any new-style records would become invalid.
        migrationBuilder.Sql("""
            ALTER TABLE operations.operation_line_source_allocations
                DROP CONSTRAINT chk_operation_source_allocation_piece_lot,
                ADD CONSTRAINT chk_operation_source_allocation_piece_lot
                CHECK (entry_mode = 'Packs' OR source_opened_piece_lot_id IS NOT NULL);
            DROP TRIGGER check_sealed_sale_piece_source ON operations.operation_line_source_allocations;
            DROP FUNCTION operations.check_sealed_sale_piece_source();
            """);
    }
}

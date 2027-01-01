# User manual

This edition covers the workflows observed in the isolated QA browser. Some operations and role permissions still require verification. Contact your system administrator if a control is unavailable. Follow your organization's approval process.

## Admin

### Purpose and sign-in

Admin oversees general configuration and business operations. Open the Lensee sign-in page, enter your assigned username and password, and select Sign in. The Overview opens after successful sign-in. Use the navigation menu to open Operations, Notifications, Payments, Accounts, Reports, Inventory, Supply, CRM, Stocktake or Admin as available.

### Receive a shipment

1. Open Supply and start a new shipment.
2. Select the supplier and destination, enter the invoice reference, and add the product and quantity. Enter the expiry when required.
3. Save the shipment, select it in the list, and confirm it.
4. Start receiving. Enter the actual expiry and counted quantity, then confirm receiving.
5. Wait for the receipt acknowledgement. Check that the shipment shows Received and verify the quantity in Inventory.

The warehouse employee can now see the received stock. Check the destination and counted quantity before confirming. If the receipt is unclear, inspect the shipment and Inventory before creating another receipt.

### Transfer and sell stock

1. In Operations, create a Warehouse Transfer. Select the source, destination, SKU, expiry and quantity, then save.
2. Locate the transfer and confirm, ship and receive it in sequence. Check its status and the destination balance.
3. For a wholesale sale, select Wholesale Sale, the source and merchant. Add the SKU, expiry, quantity and price. Select the appropriate payment method and save.
4. Confirm, ship, receive and complete the sale as the actions become available. Check the merchant history and outstanding balance before collecting payment.

Do not submit the same sale twice. If a status appears stale, reopen the operation and check its reference before retrying.

### Confirm a return

1. In Operations, create a Return draft. Select the receiving location and merchant when applicable, then enter the product, expiry, quantity and price.
2. Find the draft and select Confirm. Review the quantities in the confirmation window.
3. If the return exceeds the recorded physical pieces for that product, enter a free-text explanation in the same window before confirming.
4. Check the confirmed operation and stock. In Payments, an authorized Accountant, Admin or ERPAdmin can resolve the pending return settlement using cash, a balance reduction or a split.

Damaged goods enter normal stock until an employee completes a separate Write-off operation. Expiry restrictions continue to apply. The system does not schedule or record a write-off task.

### Review a merchant expiry recall

1. Open Notifications and locate the merchant, product and expiry group.
2. Expand the group to review source transactions. Check the quantities by SKU and the physical stock found.
3. Select the return action, choose the receiving location, enter the quantities found and submit the draft.
4. In Operations, find the return and confirm it. Review the confirmation and resulting stock.
5. If the remaining pieces are not on the shelf, use the no-stock action only after checking with the merchant. Enter the reason and confirm.
6. Check the recall list and the merchant expiry recall report after closure.

A partial return leaves the remaining quantity open. A no-stock decision closes that remainder. If confirmation fails, inspect the existing draft and recall before creating another.

### Count stock

1. Open Stocktake and select the location. Enter identifying notes and open a session.
2. Search for the SKU, enter the expiry and actual pack and piece counts, and save the line.
3. Review the counts and confirm the session. Check the session status and Inventory.

Enter the actual physical count. A lot number is not mandatory in the verified no-lot count flow. If a count is wrong, review the session before confirming.

### Reports and documents

1. Open Reports and locate the report. Use its CSV, XLSX or PDF download control.
2. For an item-level report or document, choose the product detail level before exporting: Product, Product + batch, SKU, or SKU + batch. Stock groups by location first; Location is the first column and the same item at different locations stays on separate rows.
3. Product rows show total acquisition cost and average unit cost when the source costs and quantities are complete. SKU rows show total cost and actual unit cost; rows with different actual costs split by receipt/cost layer. Missing cost data is labeled unavailable, not zero.
4. For an official document, search the corresponding document picker for the business reference, select the correct result and use its PDF or Excel control. Lot numbers do not appear in generated reports or documents; batch views may still show expiry date.
5. Check the reference, quantities and amounts in the downloaded file. If the document is missing, verify the selected reference and your access before trying again. Financial Summary is available to Admin and CLevel; ERPAdmin does not have that Reports row.

### Payments and accounts

Use Payments to review the relevant payment and approval queue. Check the merchant, amount, method and reference before approving. Verify the resulting balance and treasury posting in Accounts when authorized. Avoid approving a payment twice. Full coverage of every payment and account action remains pending.

## ERPAdmin

### Purpose and sign-in

ERPAdmin performs ERP operations. Sign in with the assigned account and use the visible navigation. Accounts is restricted in the verified direct-navigation check. Request an authorized Finance employee to handle restricted work.

### Daily work

The isolated browser checks verified selected receipt, count, transfer, sale, recall and document workflows. Follow the corresponding Admin steps above where those controls are available. Escalate restricted actions to the appropriate employee.

## Accountant

### Purpose and sign-in

Accountant handles authorized payment and accounting work. Sign in with the assigned account and open the visible payment workspace. A scoped automated handoff was checked. A complete live operating sequence remains to be verified.

## WarehouseClerk

### Purpose and sign-in

WarehouseClerk handles assigned warehouse work. Sign in with the assigned account and use the locations and actions available to the role. Submit work for approval when required. The full live role workflow remains to be verified.

## C-Level

### Purpose and sign-in

C-Level reviews management information. Sign in with the assigned account and use the visible dashboards and reports. Full live role coverage remains to be verified.

## Recovery

Keep the operation reference and read the visible message. Check the operation status before retrying. If the status is unclear or an action is unavailable, contact the responsible administrator with the reference and message. Never share passwords.

## Verified company handoff

### Accountant — collect against a sale

1. Open Payments and choose the merchant view.
2. Select the merchant and load the balance.
3. Open the collection form. Enter the sale operation reference and leave the field to display the operation preview.
4. Verify the merchant and amount. Select the payment method and finance account, enter a note and submit.
5. Wait for the approval message. An Admin reviews the collection before it is posted.

### Admin — approve the collection

1. Open Payments, select the merchant and load the balance.
2. Review the pending collection and choose Approve. Confirm the dialog.
3. Wait for the approval message and load the balance again. In the verified EGP 125 example, the amount due becomes 0.00.

### WarehouseClerk, ERPAdmin and CLevel — verify the handoff

The Roxy clerk opens Inventory, searches for the SKU and selects it to check the remaining balance. ERPAdmin opens Operations and includes completed operations to find the sale reference. CLevel opens Reports and checks the operation and payment rows. The verified example shows EGP 125 paid and 0.00 remaining.

These steps cover the verified handoff. Other role operations still need live verification.

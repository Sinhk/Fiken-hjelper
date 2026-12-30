using System.Text.Json.Serialization;

namespace FikenHjelper.Core.Fiken;

public sealed record FikenCompany(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("organizationNumber")] string? OrganizationNumber,
    [property: JsonPropertyName("vatType")] string? VatType,
    [property: JsonPropertyName("hasApiAccess")] bool HasApiAccess,
    [property: JsonPropertyName("testCompany")] bool TestCompany);

public sealed record FikenContact(
    [property: JsonPropertyName("contactId")] long ContactId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("organizationNumber")] string? OrganizationNumber,
    [property: JsonPropertyName("customerNumber")] int? CustomerNumber,
    [property: JsonPropertyName("customerAccountCode")] string? CustomerAccountCode,
    [property: JsonPropertyName("customer")] bool Customer,
    [property: JsonPropertyName("supplier")] bool Supplier,
    [property: JsonPropertyName("inactive")] bool Inactive,
    [property: JsonPropertyName("daysUntilInvoicingDueDate")] int? DaysUntilInvoicingDueDate,
    [property: JsonPropertyName("groups")] IReadOnlyList<string>? Groups,
    [property: JsonPropertyName("supplierNumber")] int? SupplierNumber = null,
    [property: JsonPropertyName("supplierAccountCode")] string? SupplierAccountCode = null);

public sealed record FikenCreateContactRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("customer")] bool Customer = true,
    [property: JsonPropertyName("organizationNumber")] string? OrganizationNumber = null);

public sealed record FikenProject(
    [property: JsonPropertyName("projectId")] long ProjectId,
    [property: JsonPropertyName("number")] string? Number,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("startDate")] string? StartDate,
    [property: JsonPropertyName("endDate")] string? EndDate,
    [property: JsonPropertyName("completed")] bool Completed);

public sealed record FikenAccount(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name);

public sealed record FikenBankAccount(
    [property: JsonPropertyName("bankAccountId")] long BankAccountId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("accountCode")] string? AccountCode,
    [property: JsonPropertyName("bankAccountNumber")] string? BankAccountNumber,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("inactive")] bool Inactive,
    [property: JsonPropertyName("reconciledBalance")] long? ReconciledBalance = null,
    [property: JsonPropertyName("reconciledDate")] string? ReconciledDate = null);

/// <summary>Banksaldo fra <c>GET /bankBalances</c>. Beløp i øre.</summary>
public sealed record FikenBankBalance(
    [property: JsonPropertyName("source")] string? Source,
    [property: JsonPropertyName("bankAccountId")] long? BankAccountId,
    [property: JsonPropertyName("bankAccountCode")] string? BankAccountCode,
    [property: JsonPropertyName("date")] string? Date,
    [property: JsonPropertyName("amount")] long? Amount);

/// <summary>Bokført kontosaldo per dato fra <c>GET /accountBalances</c>. Beløp i øre.</summary>
public sealed record FikenAccountBalance(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("balance")] long Balance);

public sealed record FikenInvoiceDraftLineRequest(
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("unitPrice")] long? UnitPrice,
    [property: JsonPropertyName("vatType")] string? VatType,
    [property: JsonPropertyName("quantity")] decimal Quantity,
    [property: JsonPropertyName("incomeAccount")] string? IncomeAccount,
    [property: JsonPropertyName("comment")] string? Comment = null);

public sealed record FikenInvoiceDraftRequest(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("issueDate")] string? IssueDate,
    [property: JsonPropertyName("daysUntilDueDate")] int DaysUntilDueDate,
    [property: JsonPropertyName("invoiceText")] string? InvoiceText,
    [property: JsonPropertyName("yourReference")] string? YourReference,
    [property: JsonPropertyName("ourReference")] string? OurReference,
    [property: JsonPropertyName("orderReference")] string? OrderReference,
    [property: JsonPropertyName("lines")] IReadOnlyList<FikenInvoiceDraftLineRequest> Lines,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("bankAccountNumber")] string? BankAccountNumber,
    [property: JsonPropertyName("customerId")] long CustomerId,
    [property: JsonPropertyName("projectId")] long? ProjectId,
    [property: JsonPropertyName("uuid")] string? Uuid = null);

public sealed record FikenInvoiceLine(
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("comment")] string? Comment = null,
    [property: JsonPropertyName("quantity")] decimal? Quantity = null,
    [property: JsonPropertyName("unitPrice")] long? UnitPrice = null,
    [property: JsonPropertyName("net")] long? Net = null,
    [property: JsonPropertyName("vat")] long? Vat = null,
    [property: JsonPropertyName("gross")] long? Gross = null,
    [property: JsonPropertyName("netInNok")] long? NetInNok = null,
    [property: JsonPropertyName("vatInNok")] long? VatInNok = null,
    [property: JsonPropertyName("grossInNok")] long? GrossInNok = null,
    [property: JsonPropertyName("incomeAccount")] string? IncomeAccount = null,
    [property: JsonPropertyName("vatType")] string? VatType = null,
    [property: JsonPropertyName("vatInPercent")] decimal? VatInPercent = null,
    [property: JsonPropertyName("discount")] decimal? Discount = null,
    [property: JsonPropertyName("productId")] long? ProductId = null,
    [property: JsonPropertyName("productName")] string? ProductName = null);

public sealed record FikenInvoiceDraftSummary(
    [property: JsonPropertyName("draftId")] long DraftId,
    [property: JsonPropertyName("uuid")] string? Uuid,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("issueDate")] string? IssueDate,
    [property: JsonPropertyName("daysUntilDueDate")] int? DaysUntilDueDate,
    [property: JsonPropertyName("invoiceText")] string? InvoiceText,
    [property: JsonPropertyName("orderReference")] string? OrderReference,
    [property: JsonPropertyName("net")] long? Net,
    [property: JsonPropertyName("gross")] long? Gross,
    [property: JsonPropertyName("projectId")] long? ProjectId,
    [property: JsonPropertyName("customers")] IReadOnlyList<FikenContact>? Customers,
    [property: JsonPropertyName("yourReference")] string? YourReference = null,
    [property: JsonPropertyName("ourReference")] string? OurReference = null,
    [property: JsonPropertyName("currency")] string? Currency = null,
    [property: JsonPropertyName("bankAccountNumber")] string? BankAccountNumber = null,
    [property: JsonPropertyName("lines")] IReadOnlyList<FikenInvoiceLine>? Lines = null);

public sealed record FikenJournalEntryLine(
    [property: JsonPropertyName("amount")] long Amount,
    [property: JsonPropertyName("account")] string? Account,
    [property: JsonPropertyName("vatCode")] string? VatCode,
    [property: JsonPropertyName("projectId")] IReadOnlyList<long>? ProjectId);

public sealed record FikenJournalEntry(
    [property: JsonPropertyName("journalEntryId")] long JournalEntryId,
    [property: JsonPropertyName("transactionId")] long? TransactionId,
    [property: JsonPropertyName("transactionType")] string? TransactionType,
    [property: JsonPropertyName("journalEntryNumber")] int? JournalEntryNumber,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("date")] string? Date,
    [property: JsonPropertyName("lines")] IReadOnlyList<FikenJournalEntryLine>? Lines,
    [property: JsonPropertyName("deleted")] bool Deleted = false,
    [property: JsonPropertyName("attachments")] IReadOnlyList<FikenAttachment>? Attachments = null);

public sealed record FikenTransaction(
    [property: JsonPropertyName("transactionId")] long TransactionId,
    [property: JsonPropertyName("createdDate")] string? CreatedDate,
    [property: JsonPropertyName("lastModifiedDate")] string? LastModifiedDate,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("entries")] IReadOnlyList<FikenJournalEntry>? Entries,
    [property: JsonPropertyName("deleted")] bool Deleted = false);

/// <summary>Kundefaktura fra <c>GET /invoices</c>. Beløp i øre.</summary>
public sealed record FikenInvoice(
    [property: JsonPropertyName("invoiceId")] long InvoiceId,
    [property: JsonPropertyName("invoiceNumber")] long? InvoiceNumber,
    [property: JsonPropertyName("issueDate")] string? IssueDate,
    [property: JsonPropertyName("dueDate")] string? DueDate,
    [property: JsonPropertyName("gross")] long? Gross,
    [property: JsonPropertyName("grossInNok")] long? GrossInNok,
    [property: JsonPropertyName("orderReference")] string? OrderReference,
    [property: JsonPropertyName("kid")] string? Kid,
    [property: JsonPropertyName("customer")] FikenContact? Customer,
    [property: JsonPropertyName("sale")] FikenSale? Sale,
    [property: JsonPropertyName("project")]
    [property: JsonConverter(typeof(FikenProjectRefListConverter))]
    IReadOnlyList<FikenProjectRef>? Projects,
    [property: JsonPropertyName("net")] long? Net = null,
    [property: JsonPropertyName("vat")] long? Vat = null,
    [property: JsonPropertyName("netInNok")] long? NetInNok = null,
    [property: JsonPropertyName("vatInNok")] long? VatInNok = null,
    [property: JsonPropertyName("currency")] string? Currency = null,
    [property: JsonPropertyName("invoiceText")] string? InvoiceText = null,
    [property: JsonPropertyName("yourReference")] string? YourReference = null,
    [property: JsonPropertyName("ourReference")] string? OurReference = null,
    [property: JsonPropertyName("bankAccountNumber")] string? BankAccountNumber = null,
    [property: JsonPropertyName("invoiceDraftUuid")] string? InvoiceDraftUuid = null,
    [property: JsonPropertyName("lines")] IReadOnlyList<FikenInvoiceLine>? Lines = null);

public sealed record CreatedResourceResult(long? Id, Uri? Location);

namespace GeneralExpenses.Api;

public record RecognizedReceiptItem(string Name, decimal? Quantity, long? UnitAmount, string? Warning,
    string? Unit = null, long? Amount = null, long? OriginalUnitAmount = null, long? Discount = null);
public record ReceiptAdjustment(string Label, long? Amount, bool ForItem, bool IncludedInItems = false);
public record ReceiptRecognitionValidation(long? ItemsTotal, long? Difference, bool ExplainedByAdjustments);
public record RecognizedReceiptPhoto(RecognizedReceiptItem[] Items, long? Total, bool HasReceiptEvidence,
    ReceiptAdjustment[] Adjustments, ReceiptRecognitionValidation Validation,
    long? PrintedTotal, long? QrTotal, string[] Warnings, long? Subtotal, ReceiptCategory ReceiptCategory = ReceiptCategory.Other);

public interface IReceiptRecognizer
{
    Task<RecognizedReceiptPhoto> RecognizeAsync(Stream photo, string contentType, CancellationToken ct);
}

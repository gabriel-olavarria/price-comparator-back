namespace PriceComparator.Domain.ValueObjects;

public sealed record Promotion
{
    public string Name { get; set; } = string.Empty;
    public string UnitPrice { get; set; } = string.Empty;
    public string? OfferPrice { get; set; } = string.Empty;
    public string? DateInit { get; set; } = string.Empty;
    public string? DateEnd { get; set; } = string.Empty;
    public string? Quantity { get; set; } = string.Empty;
    public string? Type { get; set; } = string.Empty;
    public string? Description { get; set; } = string.Empty;
}
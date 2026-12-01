using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using PriceComparator.Application.Interfaces.DependencyInjection;
using PriceComparator.Domain.Entities;
using PriceComparator.Domain.Enums;
using PriceComparator.Domain.Services;
using PriceComparator.Domain.ValueObjects;

namespace PriceComparator.Infrastructure.ProductOffers.Jumbo;

public sealed class JumboProductParser : ISingletonDependency
{
    private static readonly Uri JumboBaseUri = new("https://www.jumbo.cl");

    public async Task<IReadOnlyCollection<Product>> ParseAsync(string html, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return [];
        }

        var parser = new HtmlParser();
        var document = await parser.ParseDocumentAsync(html, cancellationToken);
        
        var categoriesByProductUrl = GetCategoriesByProductUrl(document);

        Console.WriteLine($"Productos con categorías en Jumbo: " + $"{categoriesByProductUrl.Count}");

        /*
         * Los datos principales vienen en un JSON-LD
         * cuyo @type es ItemList.
         */
        var jsonLdElement = FindProductItemList(document);

        if (jsonLdElement is null || string.IsNullOrWhiteSpace(jsonLdElement.TextContent))
        {
            Console.WriteLine("No se encontró el JSON-LD ItemList de Jumbo.");
            return [];
        }

        using var jsonDocument = JsonDocument.Parse(jsonLdElement.TextContent);
        var offers = ParseProducts(jsonDocument.RootElement, categoriesByProductUrl);
        Console.WriteLine($"Productos extraídos desde Jumbo: {offers.Count}");

        return offers;
    }

    private static IReadOnlyDictionary<string, IReadOnlyCollection<string>> GetCategoriesByProductUrl(IDocument document)
    {
        var result = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.OrdinalIgnoreCase);
        var productLinks = document.QuerySelectorAll("a[data-gtm-product-click][href]");

        foreach (var productLink in productLinks)
        {
            var productUrl = productLink.GetAttribute("href");
            var encodedAnalyticsJson = productLink.GetAttribute("data-gtm-product-click");

            if (string.IsNullOrWhiteSpace(productUrl) || string.IsNullOrWhiteSpace(encodedAnalyticsJson))
            {
                continue;
            }

            /*
             * Convierte &quot; en comillas normales.
             *
             * AngleSharp normalmente ya decodifica atributos,
             * pero HtmlDecode hace que el código sea tolerante
             * si todavía quedan entidades HTML.
             */
            var analyticsJson = WebUtility.HtmlDecode(encodedAnalyticsJson);

            try
            {
                using var analyticsDocument = JsonDocument.Parse(analyticsJson);
                var root = analyticsDocument.RootElement;

                if (!TryGetString(root, "category", out var categoryPath))
                {
                    continue;
                }

                var categories = categoryPath
                    .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(category => !string.IsNullOrWhiteSpace(category))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

                if (categories.Length == 0)
                {
                    continue;
                }

                var normalizedPath = NormalizeProductPath(productUrl);
                result[normalizedPath] = categories;
            }
            catch (JsonException exception)
            {
                Console.WriteLine("No se pudo leer " + "data-gtm-product-click: " + exception.Message);
            }
        }

        return result;
    }

    private static IElement? FindProductItemList(IDocument document)
    {
        var jsonLdElements = document.QuerySelectorAll("script[type='application/ld+json']");

        foreach (var element in jsonLdElements)
        {
            if (string.IsNullOrWhiteSpace(element.TextContent))
            {
                continue;
            }

            try
            {
                using var jsonDocument = JsonDocument.Parse(element.TextContent);
                var root = jsonDocument.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (TryGetString(root, "@type", out var type) && string.Equals(type, "ItemList", StringComparison.OrdinalIgnoreCase))
                {
                    return element;
                }
            }
            catch (JsonException)
            {
                /*
                 * Puede haber otros scripts JSON-LD
                 * no válidos o con estructuras diferentes.
                 */
            }
        }

        return null;
    }

    private static IReadOnlyCollection<Product> ParseProducts(JsonElement root, IReadOnlyDictionary<string, IReadOnlyCollection<string>> categoriesByProductUrl)
    {
        if (!root.TryGetProperty("itemListElement", out var itemListElement) || itemListElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var offers = new List<Product>();

        foreach (var listItem in itemListElement.EnumerateArray())
        {
            var offer = TryCreateProductOffer(listItem, categoriesByProductUrl);

            if (offer is not null)
            {
                offers.Add(offer);
            }
        }

        return offers
            .GroupBy(offer => offer.ProductUrl)
            .Select(group => group.First())
            .ToArray();
    }

    private static Product? TryCreateProductOffer(JsonElement listItem, IReadOnlyDictionary<string, IReadOnlyCollection<string>> categoriesByProductUrl)
    {
        if (!listItem.TryGetProperty("item", out var product) || product.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetString(product, "name", out var name))
        {
            return null;
        }

        if (!TryGetString(product, "url", out var productUrlText))
        {
            return null;
        }

        if (!TryCreateAbsoluteUri(productUrlText, out var productUrl))
        {
            return null;
        }
        
        string? slug = null;
        if (TryGetString(product, "slug", out var productSlug))
        {
            slug = productSlug;
        }
        
        Uri? imageUrl = null;
        if (TryGetString(product, "image", out var imageUrlText))
        {
            Uri.TryCreate(imageUrlText, UriKind.Absolute, out imageUrl);
        }

        string? brand = null;
        if (product.TryGetProperty("brand", out var brandElement) && brandElement.ValueKind == JsonValueKind.Object &&
            TryGetString(brandElement, "name", out var brandName))
        {
            brand = brandName;
        }

        if (!product.TryGetProperty("offers", out var offerElement) || offerElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!TryGetDecimal(offerElement, "price", out var price) || price <= 0)
        {
            return null;
        }
        
        Promotion? selectedPromotion = null;
        if (offerElement.TryGetProperty("promotions", out var promotions) &&
            promotions.ValueKind == JsonValueKind.Array &&
            promotions.GetArrayLength() > 0)
        {
            var promotion = promotions.EnumerateArray().Any(p =>
                p.TryGetProperty("paymentMethods", out var method) && method.ValueEquals("CENCOSUD_CARD"))
                ? promotions.EnumerateArray().First(p => p.TryGetProperty("paymentMethods", out var method) && method.ValueEquals("CENCOSUD_CARD"))
                : promotions.EnumerateArray().LastOrDefault(p => p.TryGetProperty("paymentMethods", out var method) && method.ValueEquals("ALL"));

            selectedPromotion = MapPromotion(offerElement, promotion);

             
        
        }
        var availability = GetAvailability(offerElement);

        /*
         * El JSON-LD entrega una URL absoluta:
         *
         * https://www.jumbo.cl/producto/p
         *
         * El atributo href normalmente entrega:
         *
         * /producto/p
         *
         * Normalizamos ambos para poder relacionarlos.
         */
        var normalizedProductPath = NormalizeProductPath(productUrl.AbsolutePath);
        IReadOnlyCollection<string> categories = [];

        if (categoriesByProductUrl.TryGetValue(normalizedProductPath, out var productCategories))
        {
            categories = productCategories;
        }

        var store = new Store { Code = "JUMBO", Name = "Jumbo" };
 

        return new Product(
            name: name,
            price: price,
            store: store,
            productUrl: productUrl,
            imageUrl: imageUrl,
            brand: brand,
            sellerName: "Jumbo",
            categoriesStore: categories,
            availability: availability, 
            slug,
            selectedPromotion);
    }

    private static bool TryCreateAbsoluteUri(string value, out Uri productUrl)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
        {
            productUrl = absoluteUri;
            return true;
        }

        if (Uri.TryCreate(JumboBaseUri, value, out var relativeUri))
        {
            productUrl = relativeUri;
            return true;
        }

        productUrl = null!;
        return false;
    }

    public async Task<string> ExtractRawJsonAsync(string html, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(html))
            return "[]";

        var htmlParser = new HtmlParser();
        var document = await htmlParser.ParseDocumentAsync(html, cancellationToken);
        var categoriesByUrl = GetCategoriesByProductUrl(document);
        var products = new JsonArray();
        var productIds = new HashSet<string>();

        var scripts = document.QuerySelectorAll("script")
            .Where(script => script.TextContent.Contains("self.__next_f.push("));

        foreach (var script in scripts)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var scriptContent = script.TextContent;
            var marker = "self.__next_f.push(";
            var position = 0;

            while ((position = scriptContent.IndexOf(marker,position,StringComparison.Ordinal)) >= 0)
            {
                var start = position + marker.Length;

                if (!TryReadJsonValue(scriptContent.AsSpan(start), out var pushValue, out var consumed))
                {
                    position = start;
                    continue;
                }

                position = start + consumed;

                using (pushValue)
                {
                    var root = pushValue.RootElement;

                    if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2 || root[1].ValueKind != JsonValueKind.String)
                        continue;

                    var payload = root[1].GetString();

                    if (string.IsNullOrEmpty(payload))
                        continue;

                    var searchPosition = 0;
                    const string productMarker = "\"product\":{";

                    while ((searchPosition = payload.IndexOf(productMarker, searchPosition, StringComparison.Ordinal)) >= 0)
                    {
                        var objectStart = searchPosition + "\"product\":".Length;

                        if (!TryReadJsonValue(payload.AsSpan(objectStart), out var productDocument, out var productLength))
                        {
                            searchPosition = objectStart + 1;
                            continue;
                        }

                        searchPosition = objectStart + productLength;

                        using (productDocument)
                        {
                            var product = productDocument.RootElement;

                            if (!TryGetString(product, "productId", out var productId))
                                continue;

                            if (!productIds.Add(productId))
                                continue;

                            var productNode = JsonNode.Parse(product.GetRawText())!.AsObject();

                            if (TryGetString(product, "slug", out var slug))
                            {
                                var path = NormalizeProductPath($"/{slug}/p");

                                if (categoriesByUrl.TryGetValue(path, out var categoryNames))
                                {
                                    productNode["categoryNames"] = new JsonArray(categoryNames.Select(category => (JsonNode?)JsonValue.Create(category)).ToArray());
                                }
                            }

                            products.Add(productNode);
                        }
                    }
                }
            }
        }

        Console.WriteLine($"[JUMBO] Productos Raw extraídos: {products.Count}");

        return products.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true
            });
    }

    private static bool TryReadJsonValue(ReadOnlySpan<char> input, out JsonDocument document, out int consumed)
    {
        document = null!;
        consumed = 0;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(input.ToString());

            var reader = new Utf8JsonReader(bytes);

            document = JsonDocument.ParseValue(ref reader);
            consumed = Encoding.UTF8.GetCharCount(bytes.AsSpan(0, (int)reader.BytesConsumed));

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string NormalizeProductPath(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.AbsolutePath.TrimEnd('/');
        }

        var pathWithoutQuery = url.Split('?', StringSplitOptions.RemoveEmptyEntries)[0];

        if (!pathWithoutQuery.StartsWith('/'))
        {
            pathWithoutQuery = $"/{pathWithoutQuery}";
        }

        return pathWithoutQuery.TrimEnd('/');
    }

    private static string? GetAvailability(JsonElement offerElement)
    {
        if (!TryGetString(offerElement, "availability", out var availability))
        {
            return null;
        }

        return availability switch
        {
            "https://schema.org/InStock" => "IN_STOCK",
            "https://schema.org/OutOfStock" => "OUT_OF_STOCK",
            _ => availability
        };
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;

        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var result = property.GetString();

        if (string.IsNullOrWhiteSpace(result))
        {
            return false;
        }

        value = result.Trim();

        return true;
    }

    private static bool TryGetDecimal(JsonElement element, string propertyName, out decimal value)
    {
        value = 0;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        return property.TryGetDecimal(out value);
    }
    
 

    private static Promotion MapPromotion(JsonElement item, JsonElement promotion)
    {
        var description = ReadPromotionField(promotion, "description");
        string? dateInit = null;
        string? dateEnd = null;
        
        var range = Regex.Match(
            description ?? string.Empty,
            @"\b(?<startDay>\d{1,2})\s+(?<startMonth>[a-z]{3})(?:\s+(?<startYear>\d{4}))?\s+AL\s+(?<endDay>\d{1,2})\s+(?<endMonth>[a-z]{3})\s+(?<endYear>\d{4})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        if (range.Success)
        {
            var startMonth = (int?)NormalizerService.GetMonth(range.Groups["startMonth"].Value);
            var endMonth = (int?)NormalizerService.GetMonth(range.Groups["endMonth"].Value);
            var endYear = int.Parse(range.Groups["endYear"].Value, CultureInfo.InvariantCulture);

            var startYear = range.Groups["startYear"].Success
                ? int.Parse(range.Groups["startYear"].Value, CultureInfo.InvariantCulture)
                : endYear - (startMonth > endMonth ? 1 : 0);

            if (DateOnly.TryParseExact(
                    $"{range.Groups["startDay"].Value}/{startMonth}/{startYear:D4}",
                    "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                && DateOnly.TryParseExact(
                    $"{range.Groups["endDay"].Value}/{endMonth}/{endYear:D4}",
                    "d/M/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
                && start <= end)
            {
                dateInit = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                dateEnd = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }
        
        return new Promotion
        {
            Name = ReadPromotionField(promotion, "name") ?? string.Empty,
            UnitPrice = ReadPromotionField(item, "listPrice") ?? string.Empty,
            OfferPrice = ReadPromotionField(promotion, "value"),
            Quantity = ReadPromotionField(promotion, "mQuantity"),
            Type = ReadPromotionField(promotion, "type"),
            Description = ReadPromotionField(promotion, "description"),
            DateInit = dateInit,
            DateEnd = dateEnd
        };
    }

    private static string? ReadPromotionField(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }
}
using Riok.Mapperly.Abstractions;

namespace ShiftMapper.Benchmarks;

/// <summary>
/// THE SAME FOUR MAPS, written for Mapperly.
///
/// <para>A comparison is only worth reading if every mapper is asked the same question, so the
/// declarations below say exactly what <see cref="BenchmarkMapper"/> declares: four pairs,
/// an <c>int</c> to <c>string</c> conversion, a case-insensitive member match (<c>ISOCode</c> to
/// <c>IsoCode</c>), a <c>List</c> to <c>IReadOnlyList</c> copy, and three computed members
/// (<c>LineTotal</c>, <c>Total</c>, and a prefixed <c>Number</c>). Nothing is captured from a
/// service, so the mapper is on its fastest path.</para>
///
/// <para>Where Mapperly needs a different SPELLING to say the same thing, that spelling is used
/// rather than forcing it through a shape that suits somebody else. Where it cannot say it at
/// all, that is recorded beside the benchmark rather than papered over.</para>
///
/// <para>AutoMapper was the third mapper here until December 2026. It was removed because its
/// versions after 14.0.0 need a paid licence.</para>
///
/// <para>Mapperly is a source generator, like ShiftMapper, so it is the comparison that matters most.</para>
///
/// <para>Mapperly writes the mapping methods for the partial declarations below. A computed member
/// is expressed with <c>MapPropertyFromSource</c> naming a method that takes the whole source —
/// its way of saying what <c>ForMember(..., MapFrom(s =&gt; ...))</c> says.</para>
/// </summary>
[Mapper]
public partial class MapperlyMapper
{
    /// <summary>Mapperly matches member names case-sensitively by default, so this pair is named.</summary>
    [MapProperty(nameof(Brand.ISOCode), nameof(BrandDto.IsoCode))]
    public partial BrandDto MapToBrandDto(Brand source);

    public partial ProductDto MapToProductDto(Product source);

    [MapPropertyFromSource(nameof(InvoiceLineDto.LineTotal), Use = nameof(LineTotal))]
    public partial InvoiceLineDto MapToInvoiceLineDto(InvoiceLine source);

    [MapPropertyFromSource(nameof(InvoiceDto.Total), Use = nameof(Total))]
    [MapPropertyFromSource(nameof(InvoiceDto.Number), Use = nameof(Number))]
    public partial InvoiceDto MapToInvoiceDto(Invoice source);

    public partial List<BrandDto> MapToBrandDtoList(List<Brand> source);

    /// <summary>The flat projection, for the floor.</summary>
    public partial IQueryable<BrandDto> ProjectToBrandDto(IQueryable<Brand> source);

    public partial IQueryable<InvoiceDto> ProjectToInvoiceDto(IQueryable<Invoice> source);

    private static decimal LineTotal(InvoiceLine line) => line.Quantity * line.UnitPrice;

    private static decimal Total(Invoice invoice) => invoice.Lines.Sum(l => l.Quantity * l.UnitPrice);

    private static string Number(Invoice invoice) => "IQ/" + invoice.Number;
}

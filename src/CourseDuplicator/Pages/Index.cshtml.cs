using System.Net;
using CourseDuplicator.Models.Reservanto;
using CourseDuplicator.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CourseDuplicator.Pages;

/// <summary>
/// Hlavní stránka s duplikátorem. JSON handlery pro frontend (spec 7.1) - proxy pattern,
/// STT nikdy neopouští backend.
/// </summary>
public class IndexModel : PageModel
{
    /// <summary>Max souběžných volání Course/Get (spec 7.5).</summary>
    private const int MaxParallelCourseGets = 5;

    private readonly AuthService _authService;
    private readonly ReservantoClient _reservanto;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(AuthService authService, ReservantoClient reservanto, ILogger<IndexModel> logger)
    {
        _authService = authService;
        _reservanto = reservanto;
        _logger = logger;
    }

    public void OnGet()
    {
    }

    /// <summary>GET /?handler=Segments - seznam segmentů pro dropdown v sekci A.</summary>
    public async Task<IActionResult> OnGetSegmentsAsync(CancellationToken ct)
    {
        try
        {
            var stt = await _authService.GetValidShortTimeTokenAsync(ct);
            var segments = await _reservanto.GetSegmentsAsync(stt, ct);
            return new JsonResult(segments.Select(s => new { id = s.Id, name = s.Name }));
        }
        catch (NotAuthenticatedException)
        {
            return Unauthorized();
        }
        catch (ReservantoApiException ex)
        {
            _logger.LogError(ex, "Načtení zaměření selhalo: {StatusCode} {ResponseBody}", ex.StatusCode, ex.ResponseBody);
            return ApiError("Načtení zaměření z Reservanta selhalo.");
        }
    }

    /// <summary>Časové pravítko sekce A (spec 5A): kolik měsíců zpět a dopředu od dneška.</summary>
    private const int CourseBlocksMonthsBack = 12;
    private const int CourseBlocksMonthsAhead = 3;

    /// <summary>
    /// GET /?handler=CourseBlocks&amp;segmentId=42 - podklad pro časové pravítko v sekci A (spec 5A):
    /// kurzy zaměření, které začínají v okně posledních 12 měsíců až 3 měsíce dopředu. Stačí
    /// Course/GetList (bez Course/Get), do bloků je seskupuje frontend.
    /// </summary>
    public async Task<IActionResult> OnGetCourseBlocksAsync(int segmentId, CancellationToken ct)
    {
        if (segmentId <= 0)
            return ApiError("Neplatné zaměření.", StatusCodes.Status400BadRequest);

        // Okno zarovnané na celé týdny (po 0:00 - po 0:00, Europe/Prague): blok = kurzy se stejným
        // týdnem začátku, takže okno uprostřed týdne by krajní bloky useklo.
        var prague = TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague");
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, prague).Date;
        var from = ToPragueOffset(StartOfWeek(today.AddMonths(-CourseBlocksMonthsBack)), prague);
        var to = ToPragueOffset(StartOfWeek(today.AddMonths(CourseBlocksMonthsAhead)).AddDays(7), prague);

        try
        {
            var stt = await _authService.GetValidShortTimeTokenAsync(ct);
            var courses = await _reservanto.GetCourseListAsync(stt, segmentId, from.UtcDateTime, to.UtcDateTime, ct);

            // Jen kurzy začínající v okně - blok, který začal dřív, by byl na pravítku useknutý.
            var inWindow = courses
                .Where(c => c.StartDate >= from && c.StartDate < to)
                .OrderBy(c => c.StartDate)
                .ToList();

            _logger.LogInformation(
                "Pravítko sekce A: {CourseCount} kurzů zaměření {SegmentId} v okně {From} - {To}.",
                inWindow.Count, segmentId, from, to);

            return new JsonResult(new
            {
                from = from.ToUnixTimeSeconds(),
                to = to.ToUnixTimeSeconds(),
                courses = inWindow.Select(c => new
                {
                    id = c.Id,
                    name = c.Name,
                    startDate = c.StartDate.ToUnixTimeSeconds(),
                    endDate = c.EndDate.ToUnixTimeSeconds(),
                }),
            });
        }
        catch (NotAuthenticatedException)
        {
            return Unauthorized();
        }
        catch (ReservantoApiException ex)
        {
            _logger.LogError(ex, "Načtení kurzů pro pravítko selhalo: {StatusCode} {ResponseBody}", ex.StatusCode, ex.ResponseBody);
            return ApiError("Přehled kurzů za poslední rok se nepodařilo načíst.");
        }
    }

    /// <summary>Pondělí týdne, do kterého datum patří.</summary>
    private static DateTime StartOfWeek(DateTime date) =>
        date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    /// <summary>Půlnoc data v zadané zóně jako DateTimeOffset (se správným posunem letního času).</summary>
    private static DateTimeOffset ToPragueOffset(DateTime localDate, TimeZoneInfo zone) =>
        new(DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified), zone.GetUtcOffset(localDate));

    /// <summary>Request body POST /?handler=LoadCourses. From/To jsou UnixTimestamp (UTC sekundy).</summary>
    public record LoadCoursesRequest(int SegmentId, long From, long To);

    /// <summary>
    /// POST /?handler=LoadCourses - načte kurzy období (Course/GetList po blocích, spec 7.3),
    /// vrátí kurzy plně spadající do období i ty, které ho jen protínají (isOverlapping, spec 7.4),
    /// a pro každý dotáhne lekce přes Course/Get (spec 7.5).
    /// </summary>
    public async Task<IActionResult> OnPostLoadCoursesAsync([FromBody] LoadCoursesRequest request, CancellationToken ct)
    {
        if (request is null || request.SegmentId <= 0 || request.From >= request.To)
            return ApiError("Neplatné zadání: vyberte zaměření a období OD < DO.", StatusCodes.Status400BadRequest);

        var from = DateTimeOffset.FromUnixTimeSeconds(request.From);
        var to = DateTimeOffset.FromUnixTimeSeconds(request.To);

        try
        {
            var stt = await _authService.GetValidShortTimeTokenAsync(ct);

            var allCourses = await _reservanto.GetCourseListAsync(
                stt, request.SegmentId, from.UtcDateTime, to.UtcDateTime, ct);

            // Klientský filtr (spec 7.4): kurzy plně spadající do zadaného období + kurzy, které
            // období jen protínají (přesahující, isOverlapping). Ostatní z bloků se zahodí.
            var filtered = allCourses
                .Where(c => c.StartDate <= to && c.EndDate >= from)
                .OrderBy(c => c.StartDate)
                .ToList();
            var overlappingIds = filtered
                .Where(c => !(c.StartDate >= from && c.EndDate <= to))
                .Select(c => c.Id)
                .ToHashSet();

            // Lekce nejsou v SimpleCourseApiModel - per kurz Course/Get, max 5 souběžně (spec 7.5).
            // Načítají se i pro přesahující kurzy, aby šly zahrnout bez dalšího čekání (spec 7.4).
            using var semaphore = new SemaphoreSlim(MaxParallelCourseGets);
            var details = await Task.WhenAll(filtered.Select(async course =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    return await _reservanto.GetCourseAsync(stt, course.Id, ct);
                }
                finally
                {
                    semaphore.Release();
                }
            }));

            _logger.LogInformation(
                "Načteno {CourseCount} kurzů, z toho {OverlappingCount} přesahujících ({TotalCount} v blocích před filtrem) zaměření {SegmentId} pro období {From} - {To}.",
                details.Length, overlappingIds.Count, allCourses.Count, request.SegmentId, from, to);

            return new JsonResult(new
            {
                courses = details.Select(d => new
                {
                    originalId = d.Id,
                    name = d.Name,
                    description = d.Description,
                    bookingResourceId = d.BookingResourceId,
                    bookingResourceName = d.BookingResourceName,
                    bookingServiceId = d.BookingServiceId,
                    bookingServiceName = d.BookingServiceName,
                    capacity = d.Capacity,
                    priceWithVat = d.PriceWithVat,
                    // Course/Get vrací jako StartDate první BUDOUCÍ lekci, ne první lekci kurzu -
                    // u běžícího kurzu by se od ní špatně počítal offset konce registrace (spec 6.4, 7.5).
                    startDate = (d.Appointments.Count > 0 ? d.Appointments.Min(a => a.StartDate) : d.StartDate)
                        .ToUnixTimeSeconds(),
                    endDate = d.EndDate.ToUnixTimeSeconds(),
                    registrationEnd = d.RegistrationEnd.ToUnixTimeSeconds(),
                    isOverlapping = overlappingIds.Contains(d.Id),
                    // CalendarId není v CourseApiModel - čte se z první lekce (spec 7.6), pro fázi vytváření.
                    calendarId = d.Appointments.Count > 0 ? d.Appointments[0].CalendarId : (int?)null,
                    lections = d.Appointments
                        .OrderBy(a => a.StartDate)
                        .Select(a => new
                        {
                            start = a.StartDate.ToUnixTimeSeconds(),
                            end = a.EndDate.ToUnixTimeSeconds(),
                        }),
                }),
            });
        }
        catch (NotAuthenticatedException)
        {
            return Unauthorized();
        }
        catch (ReservantoApiException ex)
        {
            _logger.LogError(ex, "Načtení kurzů selhalo: {StatusCode} {ResponseBody}", ex.StatusCode, ex.ResponseBody);
            return ApiError("Načtení kurzů z Reservanta selhalo. Zkuste to prosím znovu.");
        }
    }

    /// <summary>Request body POST /?handler=CheckPeriod. From/To jsou UnixTimestamp (UTC sekundy).</summary>
    public record CheckPeriodRequest(int SegmentId, long From, long To);

    /// <summary>
    /// POST /?handler=CheckPeriod - kontrola, zda v cílovém období již existují kurzy.
    /// Na rozdíl od LoadCourses stačí průnik intervalů (kurz přesahující hranici období se počítá taky).
    /// </summary>
    public async Task<IActionResult> OnPostCheckPeriodAsync([FromBody] CheckPeriodRequest request, CancellationToken ct)
    {
        if (request is null || request.SegmentId <= 0 || request.From >= request.To)
            return ApiError("Neplatné zadání kontroly období.", StatusCodes.Status400BadRequest);

        var from = DateTimeOffset.FromUnixTimeSeconds(request.From);
        var to = DateTimeOffset.FromUnixTimeSeconds(request.To);

        try
        {
            var stt = await _authService.GetValidShortTimeTokenAsync(ct);
            var courses = await _reservanto.GetCourseListAsync(
                stt, request.SegmentId, from.UtcDateTime, to.UtcDateTime, ct);

            var overlapping = courses
                .Where(c => c.StartDate <= to && c.EndDate >= from)
                .OrderBy(c => c.StartDate)
                .ToList();

            return new JsonResult(new
            {
                count = overlapping.Count,
                names = overlapping.Take(5).Select(c => c.Name),
                // Rozsahy pro časové pravítko sekce C (spec 5C, 7.7).
                courses = overlapping.Select(c => new
                {
                    id = c.Id,
                    name = c.Name,
                    startDate = c.StartDate.ToUnixTimeSeconds(),
                    endDate = c.EndDate.ToUnixTimeSeconds(),
                }),
            });
        }
        catch (NotAuthenticatedException)
        {
            return Unauthorized();
        }
        catch (ReservantoApiException ex)
        {
            _logger.LogError(ex, "Kontrola období selhala: {StatusCode} {ResponseBody}", ex.StatusCode, ex.ResponseBody);
            return ApiError("Kontrolu kurzů v novém období se nepodařilo provést.");
        }
    }

    /// <summary>Max souběžných volání Course/Create (spec 5F).</summary>
    private const int MaxParallelCourseCreates = 3;

    // Request body POST /?handler=CreateCourses (spec 7.2). Datumy jsou UnixTimestamp (UTC sekundy).
    public record CreateCoursesRequest(CreateGlobalSettings? GlobalSettings, List<CreateCourseItem>? Courses);
    public record CreateGlobalSettings(bool SingleLectionBookingEnabled, long? SingleLectionBookingFrom);
    public record CreateCourseItem(
        string? Name, string? Description, int SegmentId, int BookingResourceId, int? BookingServiceId,
        int Capacity, decimal? PriceWithVat, long RegistrationEnd, int? CalendarId, List<CreateLectionItem>? Lections);
    public record CreateLectionItem(long Start, int LengthMinutes);

    /// <summary>Výsledek vytvoření jednoho kurzu (JSON pro frontend, camelCase).</summary>
    public record CreateCourseResult(string OriginalName, bool Success, int? NewCourseId, string? Error);

    /// <summary>
    /// POST /?handler=CreateCourses - vytvoří kurzy přes Course/Create, max 3 paralelně.
    /// Chyba jednoho kurzu nezastaví ostatní (spec 5F); výsledky se vrací per kurz.
    /// </summary>
    public async Task<IActionResult> OnPostCreateCoursesAsync([FromBody] CreateCoursesRequest request, CancellationToken ct)
    {
        if (request?.Courses is not { Count: > 0 })
            return ApiError("Žádné kurzy k vytvoření.", StatusCodes.Status400BadRequest);

        foreach (var (course, index) in request.Courses.Select((c, i) => (c, i)))
        {
            if (string.IsNullOrWhiteSpace(course.Name))
                return ApiError($"Kurz #{index + 1} nemá název.", StatusCodes.Status400BadRequest);
            if (course.SegmentId <= 0 || course.BookingResourceId <= 0 || course.Capacity <= 0 || course.RegistrationEnd <= 0)
                return ApiError($"Kurz \"{course.Name}\" má neúplná povinná pole.", StatusCodes.Status400BadRequest);
            if (course.Lections is not { Count: > 0 } || course.Lections.Any(l => l.Start <= 0 || l.LengthMinutes <= 0))
                return ApiError($"Kurz \"{course.Name}\" nemá žádnou platnou lekci.", StatusCodes.Status400BadRequest);
        }

        var globalSettings = request.GlobalSettings ?? new CreateGlobalSettings(false, null);

        try
        {
            // STT se sdílí přes celý batch; při expiraci uprostřed ho regeneruje první neúspěšný
            // task (serializovaně přes zámek), ostatní převezmou novou hodnotu.
            var currentStt = await _authService.GetValidShortTimeTokenAsync(ct);
            using var sttLock = new SemaphoreSlim(1, 1);

            async Task<string> RefreshSttAsync(string failedStt)
            {
                await sttLock.WaitAsync(ct);
                try
                {
                    if (currentStt == failedStt)
                    {
                        _authService.InvalidateShortTimeToken();
                        currentStt = await _authService.GetValidShortTimeTokenAsync(ct);
                    }
                    return currentStt;
                }
                finally
                {
                    sttLock.Release();
                }
            }

            using var semaphore = new SemaphoreSlim(MaxParallelCourseCreates);
            var results = await Task.WhenAll(request.Courses.Select(async course =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    return await CreateOneCourseAsync(course, globalSettings, () => currentStt, RefreshSttAsync, ct);
                }
                finally
                {
                    semaphore.Release();
                }
            }));

            var successCount = results.Count(r => r.Success);
            _logger.LogInformation(
                "Batch duplikace dokončen: {SuccessCount}/{TotalCount} kurzů vytvořeno úspěšně.",
                successCount, results.Length);

            return new JsonResult(new { results });
        }
        catch (NotAuthenticatedException)
        {
            return Unauthorized();
        }
    }

    private async Task<CreateCourseResult> CreateOneCourseAsync(
        CreateCourseItem course,
        CreateGlobalSettings globalSettings,
        Func<string> getStt,
        Func<string, Task<string>> refreshSttAsync,
        CancellationToken ct)
    {
        var createRequest = new CourseCreateRequest
        {
            Name = course.Name,
            Description = course.Description,
            SegmentId = course.SegmentId,
            BookingResourceId = course.BookingResourceId,
            BookingServiceId = course.BookingServiceId,
            CalendarId = course.CalendarId,
            Capacity = course.Capacity,
            PriceWithVat = course.PriceWithVat,
            RegistrationEnd = DateTimeOffset.FromUnixTimeSeconds(course.RegistrationEnd),
            SingleLectionBookingEnabled = globalSettings.SingleLectionBookingEnabled,
            SingleLectionBookingFrom = globalSettings.SingleLectionBookingFrom is { } from
                ? DateTimeOffset.FromUnixTimeSeconds(from)
                : null,
            Lections = course.Lections!.Select(l => new Lection
            {
                Start = DateTimeOffset.FromUnixTimeSeconds(l.Start),
                LengthMinutes = l.LengthMinutes,
            }).ToList(),
        };

        var stt = getStt();
        var sttRefreshed = false;

        while (true)
        {
            try
            {
                var newCourseId = await _reservanto.CreateCourseAsync(stt, createRequest, ct);
                _logger.LogInformation(
                    "Kurz \"{CourseName}\" zduplikován jako Id={NewCourseId} ({LectionCount} lekcí).",
                    course.Name, newCourseId, createRequest.Lections.Count);
                return new CreateCourseResult(course.Name!, true, newCourseId, null);
            }
            catch (ReservantoApiException ex) when (
                ex.StatusCode == HttpStatusCode.Unauthorized && !sttRefreshed)
            {
                // STT vypršel uprostřed batche: regenerovat a retry once (spec 8).
                sttRefreshed = true;
                stt = await refreshSttAsync(stt);
            }
            catch (ReservantoApiException ex)
            {
                _logger.LogError(ex,
                    "Vytvoření kurzu \"{CourseName}\" selhalo: {StatusCode} {ResponseBody}",
                    course.Name, ex.StatusCode, ex.ResponseBody);
                var error = ex.StatusCode == HttpStatusCode.Forbidden
                    ? "Chybí oprávnění pro vytváření kurzů. Kontaktujte podporu Reservanta."
                    : ex.Message;
                return new CreateCourseResult(course.Name!, false, null, error);
            }
            catch (NotAuthenticatedException)
            {
                return new CreateCourseResult(course.Name!, false, null, "Přihlášení vypršelo - přihlaste se prosím znovu.");
            }
        }
    }

    private static JsonResult ApiError(string message, int statusCode = StatusCodes.Status502BadGateway) =>
        new(new { error = message }) { StatusCode = statusCode };
}

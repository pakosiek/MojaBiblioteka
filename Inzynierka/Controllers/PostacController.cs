
using Inzynierka.Data;
using Inzynierka.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Inzynierka.Services;

public class PostacController : Controller
{
    private const long MaksymalnyRozmiarZdjecia = 5 * 1024 * 1024;
    private const string OczekujaceZdjeciePrefix = "oczekujace:";
    private readonly ApplicationDbContext _context;
    private readonly MagazynZdjecCloudinary _magazynZdjec;
    private readonly IndeksWyszukiwaniaPostaci _indeksWyszukiwania;

    // Inicjalizuje kontroler zależnościami do bazy, środowiskiem aplikacji i magazynem zdjęć.
    public PostacController(ApplicationDbContext context, MagazynZdjecCloudinary magazynZdjec, IndeksWyszukiwaniaPostaci indeksWyszukiwania)
    {
        _context = context;
        _magazynZdjec = magazynZdjec;
        _indeksWyszukiwania = indeksWyszukiwania;
    }

    // Wyświetla katalog postaci oraz, dla administratora, zgłoszenia wymagające decyzji.
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Index(string sortOrder)
    {
        // Zapisujemy aktualne sortowanie dla widoku
        ViewData["CurrentSort"] = sortOrder;

        // Pobieramy wszystkie postacie i ich przypisania do gier
        var postacie = _context.Postacie
            .Include(p => p.PostaciZasobow)
                .ThenInclude(pz => pz.ZasobCyfrowy)
            .AsQueryable();

        ViewBag.OczekujaceEdycje = await _context.EdycjePostaci
            .Include(e => e.Postac)
            .Where(e => e.Status == Inzynierka.Models.StatusZasobu.Oczekujacy)
            .OrderBy(e => e.Postac.ImieINazwisko)
            .ThenBy(e => e.DataZgloszenia)
            .ToListAsync();

        if (sortOrder == "wymaga_akcji")
        {
            // Wyciągamy ID postaci, które mają jakieś oczekujące edycje
            var edytowanePostacieIds = ((List<Inzynierka.Models.EdycjaPostaci>)ViewBag.OczekujaceEdycje)
                .Select(e => e.PostacId)
                .ToList();

            // Sortujemy: nowa postać, nowe przypisanie lub nowa propozycja edycji
            postacie = postacie.Where(p =>
                p.Status == Inzynierka.Models.StatusZasobu.Oczekujacy ||
                p.PostaciZasobow.Any(pz => pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy ||
                                           pz.CzyOczekujeNaUsuniecie) ||
                edytowanePostacieIds.Contains(p.Id)).OrderBy(p => p.ImieINazwisko);
        }
        else
        {
            postacie = postacie.OrderBy(p => p.ImieINazwisko);
        }

        return View(await postacie.ToListAsync());
    }

    // Prezentuje zatwierdzoną postać wraz z jej zatwierdzonymi przypisaniami do zasobów.
    [AllowAnonymous]
    public async Task<IActionResult> Details(int? id, int? zasobCyfrowyId, string? returnUrl)
    {
        if (id == null)
            return NotFound();

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        bool administrator = User.IsInRole("Admin");
        var postac = await _context.Postacie
            .Where(p => administrator || p.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
            .Include(p => p.PostaciZasobow.Where(pz =>
                pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony))
                .ThenInclude(pz => pz.ZasobCyfrowy)
                    .ThenInclude(z => z.Kategoria)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (postac == null)
        {
            return NotFound();
        }

        var dostępneZasobyIds = postac.PostaciZasobow
            .Select(pz => pz.ZasobCyfrowyId)
            .ToHashSet();
        var wybranyZasobId = zasobCyfrowyId.HasValue && dostępneZasobyIds.Contains(zasobCyfrowyId.Value)
            ? zasobCyfrowyId
            : postac.PostaciZasobow
                .OrderBy(pz => pz.ZasobCyfrowy.Kategoria.Nazwa)
                .ThenBy(pz => pz.ZasobCyfrowy.Tytul)
                .Select(pz => (int?)pz.ZasobCyfrowyId)
                .FirstOrDefault();
        var ulubioneZasobyIds = string.IsNullOrEmpty(userId)
            ? new List<int?>()
            : await _context.UlubionePostacie
                .Where(u => u.PostacId == postac.Id && u.UzytkownikId == userId)
                .Select(u => u.ZasobCyfrowyId)
                .ToListAsync();

        ViewBag.UlubioneZasobyIds = ulubioneZasobyIds;
        ViewBag.WybranyZasobId = wybranyZasobId;
        ViewBag.IsFavorite = ulubioneZasobyIds.Contains(wybranyZasobId);
        ViewBag.ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;

        ViewBag.PodgladZdjecia = administrator && postac.SciezkaZdjecia?.StartsWith(OczekujaceZdjeciePrefix, StringComparison.Ordinal) == true
            ? Url.Action(nameof(PodgladPostaci), new { id = postac.Id })
            : postac.SciezkaZdjecia;

        return View(postac);
    }

    // Przygotowuje formularz zgłoszenia nowej postaci, opcjonalnie powiązanej z zasobem.
    [Authorize]
    public IActionResult Create(int? zasobId)
    {
        ViewBag.ZasobId = zasobId;
        return View();
    }

    // Waliduje zgłoszenie nowej postaci, zapisuje zdjęcie i przekazuje dane do moderacji.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Create(
    [Bind("Id,ImieINazwisko,Opis")] Postac postac,
    IFormFile? zdjecie,
    int? zasobId,
    string? rola)
    {
        // Ignorujemy właściwości, których nie ma w formularzu
        ModelState.Remove("SciezkaZdjecia");
        ModelState.Remove("PostaciZasobow");

        // Nowe przypisanie trafia do moderacji razem z nową postacią.
        if (zasobId.HasValue && !await _context.ZasobyCyfrowe.AnyAsync(z =>
                z.Id == zasobId.Value && z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony))
            ModelState.AddModelError(nameof(zasobId), "Wybrany zasób nie istnieje albo nie jest zatwierdzony.");

        string? noweZdjecie = null;
        if (zdjecie is { Length: > 0 })
        {
            try { noweZdjecie = await ZapiszOczekujaceZdjecie(zdjecie); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { ModelState.AddModelError(nameof(zdjecie), ex.Message); }
        }

        if (ModelState.IsValid)
        {
            postac.Status = Inzynierka.Models.StatusZasobu.Oczekujacy;
            postac.SciezkaZdjecia = noweZdjecie;
            _context.Postacie.Add(postac);

            if (zasobId.HasValue)
                _context.PostacieZasobow.Add(new PostacZasobu
                {
                    ZasobCyfrowyId = zasobId.Value,
                    Postac = postac,
                    Rola = PoprawnaRola(rola),
                    StatusPrzypisania = Inzynierka.Models.StatusZasobu.Oczekujacy
                });

            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                await UsunOczekujaceZdjecie(noweZdjecie);
                TempData["ErrorMessage"] = "Nie udało się zapisać zgłoszenia. Sprawdź, czy wybrany zasób nadal istnieje.";
                ViewBag.ZasobId = zasobId;
                return View(postac);
            }

            TempData["SuccessMessage"] = "Postać została zgłoszona i oczekuje na weryfikację.";
            return zasobId.HasValue
                ? RedirectToAction("Details", "ZasobCyfrowy", new { id = zasobId.Value })
                : RedirectToAction("Index", "Home");
        }
        else
        {
            // Jeśli ModelState dalej jest zły, łapiemy nazwy błędów
            var err = string.Join(" | ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            TempData["ErrorMessage"] = "Błąd formularza: " + err;
            await UsunOczekujaceZdjecie(noweZdjecie);
        }

        // Odświeżenie widoku w razie błędu – upewniamy się, że ViewBag ma ID zasobu, inaczej strona by się zepsuła
        ViewBag.ZasobId = zasobId;
        return View(postac);
    }

    // Przygotowuje formularz edycji oraz pobiera zatwierdzone i oczekujące przypisania.
    [Authorize]
    public async Task<IActionResult> Edit(int? id, string? returnUrl)
    {
        if (id == null)
        {
            return NotFound();
        }

        bool administrator = User.IsInRole("Admin");

        // Użytkownik widzi wyłącznie zatwierdzone powiązania; moderatorowi potrzebne są też oczekujące.
        var postac = await _context.Postacie
            .Include(p => p.PostaciZasobow.Where(pz => administrator ||
                (pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                 (pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony ||
                  pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy ||
                  pz.CzyOczekujeNaUsuniecie))))
                .ThenInclude(pz => pz.ZasobCyfrowy)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (postac == null)
        {
            return NotFound();
        }

        if (!User.IsInRole("Admin") && postac.Status != Inzynierka.Models.StatusZasobu.Zatwierdzony)
            return NotFound();

        ViewBag.OczekujacaEdycja = await _context.EdycjePostaci
            .Where(e => e.PostacId == postac.Id && e.Status == Inzynierka.Models.StatusZasobu.Oczekujacy)
            .OrderByDescending(e => e.DataZgloszenia)
            .FirstOrDefaultAsync();
        ViewBag.ReturnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null;

        return View(postac);
    }

    // Zapisuje propozycje zmian postaci i przypisań, pozostawiając moderowane dane bez zmian.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Edit(
        int id,
        [Bind("Id,ImieINazwisko,Opis")] Postac postacFormularz,
        IFormFile? NoweZdjecie,
        int[]? utrzymaneZasobyIds,
        int[]? noweZasobyIds,
        string[]? noweRole,
        string? returnUrl)
    {
        if (id != postacFormularz.Id) return NotFound();

        ModelState.Remove("PostaciZasobow");
        ModelState.Remove("NoweZdjecie");
        ModelState.Remove("SciezkaZdjecia");

        if (ModelState.IsValid)
        {
            var postacWBazie = await _context.Postacie
                .Include(p => p.PostaciZasobow)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (postacWBazie == null) return NotFound();
            if (!User.IsInRole("Admin") && postacWBazie.Status != Inzynierka.Models.StatusZasobu.Zatwierdzony)
                return NotFound();

            string? proponowaneZdjecie = null;
            if (NoweZdjecie is { Length: > 0 })
            {
                try { proponowaneZdjecie = await ZapiszOczekujaceZdjecie(NoweZdjecie); }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                {
                    ModelState.AddModelError(nameof(NoweZdjecie), ex.Message);
                    return await WidokEdycjiZBledami(postacFormularz, id, returnUrl);
                }
            }

            var oczekujaceDodania = (noweZasobyIds ?? Array.Empty<int>()).Distinct().ToArray();
            var role = noweRole ?? Array.Empty<string>();
            if (role.Length != oczekujaceDodania.Length)
            {
                await UsunOczekujaceZdjecie(proponowaneZdjecie);
                TempData["ErrorMessage"] = "Nie udało się odczytać ról nowych przypisań. Odśwież formularz i spróbuj ponownie.";
                return RedirectToAction(nameof(Edit), new { id, returnUrl = BezpiecznyAdresPowrotu(returnUrl) });
            }

            var utrzymaneIds = (utrzymaneZasobyIds ?? Array.Empty<int>()).ToHashSet();
            bool zmienionoUsuwaneRelacje = false;
            foreach (var relacja in postacWBazie.PostaciZasobow.Where(pz =>
                         pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony))
            {
                bool maPozostac = utrzymaneIds.Contains(relacja.ZasobCyfrowyId);
                if (relacja.CzyOczekujeNaUsuniecie == maPozostac)
                {
                    relacja.CzyOczekujeNaUsuniecie = !maPozostac;
                    zmienionoUsuwaneRelacje = true;
                }
            }

            var istniejąceIds = postacWBazie.PostaciZasobow.Select(pz => pz.ZasobCyfrowyId).ToHashSet();
            var poprawneNoweIds = await _context.ZasobyCyfrowe
                .Where(z => oczekujaceDodania.Contains(z.Id) &&
                            z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
                .Select(z => z.Id)
                .ToListAsync();
            if (poprawneNoweIds.Count != oczekujaceDodania.Length ||
                oczekujaceDodania.Any(istniejąceIds.Contains))
            {
                await UsunOczekujaceZdjecie(proponowaneZdjecie);
                TempData["ErrorMessage"] = "Jedno z wybranych przypisań jest nieprawidłowe albo już istnieje. Odśwież formularz i spróbuj ponownie.";
                return RedirectToAction(nameof(Edit), new { id, returnUrl = BezpiecznyAdresPowrotu(returnUrl) });
            }

            bool edycjaMaZmiany = DodajPropozycjeEdycji(postacWBazie, postacFormularz, proponowaneZdjecie);
            for (int i = 0; i < oczekujaceDodania.Length; i++)
            {
                _context.PostacieZasobow.Add(new Inzynierka.Models.PostacZasobu
                {
                    PostacId = id,
                    ZasobCyfrowyId = oczekujaceDodania[i],
                    Rola = PoprawnaRola(role[i]),
                    StatusPrzypisania = Inzynierka.Models.StatusZasobu.Oczekujacy
                });
            }

            bool dodanoRelacje = oczekujaceDodania.Length > 0;
            if (!edycjaMaZmiany && !zmienionoUsuwaneRelacje && !dodanoRelacje)
            {
                await UsunOczekujaceZdjecie(proponowaneZdjecie);
                TempData["ErrorMessage"] = "Nie wprowadzono żadnych zmian.";
                return RedirectToAction(nameof(Edit), new { id, returnUrl = BezpiecznyAdresPowrotu(returnUrl) });
            }

            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                await UsunOczekujaceZdjecie(proponowaneZdjecie);
                TempData["ErrorMessage"] = "Nie udało się zapisać zgłoszonych zmian.";
                return RedirectToAction(nameof(Edit), new { id, returnUrl = BezpiecznyAdresPowrotu(returnUrl) });
            }

            TempData["SuccessMessage"] = "Propozycja zmian postaci i przypisań została wysłana do administratora i oczekuje na weryfikację.";
            return RedirectToAction(nameof(Edit), new { id = postacWBazie.Id, returnUrl = BezpiecznyAdresPowrotu(returnUrl) });
        }

        return await WidokEdycjiZBledami(postacFormularz, id, returnUrl);
    }

    // Wyszukuje zatwierdzone zasoby, do których postać może zostać zgłoszona.
    [HttpGet]
    [Authorize]
    public async Task<IActionResult> SzukajZasobowDoPostaci(int postacId, string q)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
            return Json(Array.Empty<object>());

        var przypisaneIds = await _context.PostacieZasobow
            .Where(pz => pz.PostacId == postacId)
            .Select(pz => pz.ZasobCyfrowyId)
            .ToListAsync();

        var fraza = q.Trim().ToLowerInvariant();
        var slowaFrazy = fraza.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var zasoby = await _indeksWyszukiwania.PobierzZasobyAsync();

        var wyniki = zasoby
            .Where(z => !przypisaneIds.Contains(z.Id))
            .Select(z => new
            {
                z.Id,
                z.Tytul,
                z.Kategoria,
                Trafienie = ObliczTrafienie(z.Tytul.ToLowerInvariant(), fraza, slowaFrazy)
            })
            .OrderByDescending(z => z.Trafienie)
            .ThenBy(z => z.Tytul)
            .Take(10)
            .Select(z => new { id = z.Id, tytul = z.Tytul, kategoria = z.Kategoria })
            .ToList();

        return Json(wyniki);
    }

    // Wyświetla administratorowi potwierdzenie usunięcia postaci.
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(int? id)
    {
        if (id == null)
        {
            return NotFound();
        }

        var postac = await _context.Postacie
            .FirstOrDefaultAsync(m => m.Id == id);
        if (postac == null)
        {
            return NotFound();
        }

        return View(postac);
    }

    // Zatwierdza nową postać i jej przypisania do zatwierdzonych zasobów.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Zatwierdz(int? id)
    {
        if (id == null)
        {
            return NotFound();
        }

        var postac = await _context.Postacie
            .Include(p => p.PostaciZasobow)
                .ThenInclude(pz => pz.ZasobCyfrowy)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (postac == null)
        {
            return NotFound();
        }

        if (postac.Status != Inzynierka.Models.StatusZasobu.Oczekujacy)
            return RedirectToAction(nameof(Index), new { sortOrder = "wymaga_akcji" });

        string? oczekujaceZdjecie = postac.SciezkaZdjecia;
        if (oczekujaceZdjecie?.StartsWith(OczekujaceZdjeciePrefix, StringComparison.Ordinal) == true)
        {
            var opublikowane = await _magazynZdjec.OpublikujAsync(oczekujaceZdjecie);
            postac.SciezkaZdjecia = opublikowane.Sciezka;
            postac.IdZdjeciaZewnetrznego = opublikowane.PublicId;
        }
        foreach (var relacja in postac.PostaciZasobow.Where(pz =>
                     pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy &&
                     pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony))
        {
            relacja.StatusPrzypisania = Inzynierka.Models.StatusZasobu.Zatwierdzony;
        }
        postac.Status = Inzynierka.Models.StatusZasobu.Zatwierdzony;

        _context.Update(postac);
        await _context.SaveChangesAsync();
        _indeksWyszukiwania.UniewaznijPostacie();
        await UsunOczekujaceZdjecie(oczekujaceZdjecie);
        TempData["SuccessMessage"] = "Zaakceptowano postać oraz jej oczekujące przypisania do zatwierdzonych gier.";

        return RedirectToAction(nameof(Index));
    }
    // Odrzuca oczekujące dodanie lub przywraca aktywność przypisania oczekującego na usunięcie.
    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OdrzucPrzypisanie(int postacId, int zasobId)
    {
        var relacja = await _context.PostacieZasobow
            .FirstOrDefaultAsync(pz => pz.PostacId == postacId && pz.ZasobCyfrowyId == zasobId);

        if (relacja?.CzyOczekujeNaUsuniecie == true)
        {
            relacja.CzyOczekujeNaUsuniecie = false;
            await _context.SaveChangesAsync();
            TempData["SuccessMessage"] = "Odrzucono propozycję usunięcia. Przypisanie pozostaje aktywne.";
        }
        else if (relacja?.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy)
        {
            _context.PostacieZasobow.Remove(relacja);
            await _context.SaveChangesAsync();
            TempData["SuccessMessage"] = "Odrzucono zgłoszenie nowego przypisania.";
        }

        return RedirectToAction(nameof(Weryfikuj), new { id = postacId });
    }

    // Usuwa postać oraz powiązane pliki zdjęć i propozycje oczekujące na moderację.
    [HttpPost, ActionName("Delete")]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteConfirmed(int? id)
    {
        var postac = await _context.Postacie.FindAsync(id);
        if (postac != null)
        {
            var oczekujaceZdjecia = await _context.EdycjePostaci
                .Where(e => e.PostacId == postac.Id)
                .Select(e => e.ProponowanaSciezkaZdjecia)
                .ToListAsync();
            _context.Postacie.Remove(postac);
            await _context.SaveChangesAsync();
            _indeksWyszukiwania.UniewaznijPostacie();
            await UsunZapisaneZdjecie(postac.SciezkaZdjecia, postac.IdZdjeciaZewnetrznego);
            foreach (var sciezka in oczekujaceZdjecia)
                await UsunOczekujaceZdjecie(sciezka);
        }
        return RedirectToAction(nameof(Index));
    }
    // Zwraca krótką listę zatwierdzonych postaci pasujących do zapytania wyszukiwarki.
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> SzukajAjax(string q)
    {
        // Jeśli użytkownik wpisał mniej niż 2 znaki, nic nie zwracamy
        if (string.IsNullOrWhiteSpace(q) || q.Length < 2)
            return Json(new List<object>());

        // Szukamy postaci, których imię zawiera wpisany tekst i które są zatwierdzone
        var postacie = await _context.Postacie
            .Where(p => p.ImieINazwisko.ToLower().Contains(q.ToLower()) && p.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
            .Select(p => new
            {
                id = p.Id,
                nazwa = p.ImieINazwisko,
                zdjecie = p.SciezkaZdjecia
            })
            .Take(5) // Zwracamy max 5 podpowiedzi, żeby nie zapchać ekranu
            .ToListAsync();

        return Json(postacie);
    }

    // Przygotowuje formularz przypisania istniejącej postaci do zatwierdzonego zasobu.
    [HttpGet]
    [Authorize]
    public async Task<IActionResult> PrzypiszIstniejaca(int zasobId)
    {
        var zasob = await _context.ZasobyCyfrowe
            .Where(z => z.Id == zasobId && z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
            .Select(z => new { z.Id, z.Tytul })
            .FirstOrDefaultAsync();

        if (zasob == null)
            return NotFound();

        ViewBag.ZasobId = zasob.Id;
        ViewBag.ZasobTytul = zasob.Tytul;

        return View();
    }

    // Dodaje zweryfikowane przypisanie istniejącej postaci do zasobu.
    [HttpPost]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PrzypiszIstniejaca(int zasobId, int postacId, string rola)
    {
        bool celJestDostepny = await _context.Postacie.AnyAsync(p =>
            p.Id == postacId && p.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony) &&
            await _context.ZasobyCyfrowe.AnyAsync(z =>
                z.Id == zasobId && z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony);
        if (!celJestDostepny)
        {
            TempData["ErrorMessage"] = "Wybrana postać lub zasób nie istnieje albo nie jest zatwierdzony.";
            return RedirectToAction("Index", "Home");
        }

        // Kontrola po stronie serwera chroni przed powtórnym wysłaniem formularza.
        bool czyJuzPrzypisana = await _context.PostacieZasobow
            .AnyAsync(pz => pz.ZasobCyfrowyId == zasobId && pz.PostacId == postacId);

        if (!czyJuzPrzypisana)
        {
            var nowaRelacja = new Inzynierka.Models.PostacZasobu
            {
                ZasobCyfrowyId = zasobId,
                PostacId = postacId,
                Rola = PoprawnaRola(rola)
            };

            _context.PostacieZasobow.Add(nowaRelacja);
            try { await _context.SaveChangesAsync(); }
            catch (DbUpdateException)
            {
                TempData["ErrorMessage"] = "Nie udało się dodać przypisania.";
            }
        }
        else TempData["ErrorMessage"] = "Ta postać jest już przypisana do wybranego zasobu.";

        // Po zapisaniu wracamy do szczegółów zasobu, którego dotyczyło przypisanie.
        return RedirectToAction("Details", "ZasobCyfrowy", new { id = zasobId });
    }
    // Udostępnia administratorowi zgłoszenia postaci i przypisań wraz z podglądem zdjęcia.
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Weryfikuj(int? id)
    {
        if (id == null) return NotFound();

        var postac = await _context.Postacie
            .Include(p => p.PostaciZasobow)
                .ThenInclude(pz => pz.ZasobCyfrowy)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (postac == null) return NotFound();

        ViewBag.PodgladZdjecia = postac.SciezkaZdjecia?.StartsWith(OczekujaceZdjeciePrefix) == true
            ? Url.Action(nameof(PodgladPostaci), new { id = postac.Id })
            : postac.SciezkaZdjecia;

        return View(postac);
    }

    // Tworzy bezpieczny podgląd zdjęcia oczekującej, nowej postaci.
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PodgladPostaci(int id)
    {
        var postac = await _context.Postacie.FindAsync(id);
        if (postac == null) return NotFound();
        var podglad = _magazynZdjec.UtworzPodglad(postac.SciezkaZdjecia);
        return podglad == null ? NotFound() : Redirect(podglad);
    }

    // Tworzy podgląd zdjęcia zgłoszonego w propozycji edycji postaci.
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PodgladEdycji(int id)
    {
        var edycja = await _context.EdycjePostaci.FindAsync(id);
        if (edycja == null) return NotFound();
        var podglad = _magazynZdjec.UtworzPodglad(edycja.ProponowanaSciezkaZdjecia);
        return podglad == null ? NotFound() : Redirect(podglad);
    }
    // Odrzuca nową postać lub pozostawia zatwierdzoną postać bez zmian po odrzuceniu zgłoszenia.
    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OdrzucZmianyPostaci(int id)
    {
        var postac = await _context.Postacie.FindAsync(id);
        if (postac == null) return NotFound();

        if (postac.Status == Inzynierka.Models.StatusZasobu.Oczekujacy)
        {
            // Nowa postać nie ma zatwierdzonej wersji, dlatego odrzucenie usuwa jej zgłoszenie.
            var oczekujaceZdjecia = await _context.EdycjePostaci
                .Where(e => e.PostacId == id)
                .Select(e => e.ProponowanaSciezkaZdjecia)
                .ToListAsync();
            string? zdjecie = postac.SciezkaZdjecia;
            _context.Postacie.Remove(postac);
            await _context.SaveChangesAsync();
            await UsunOczekujaceZdjecie(zdjecie);
            foreach (var sciezka in oczekujaceZdjecia)
                await UsunOczekujaceZdjecie(sciezka);
        }

        TempData["SuccessMessage"] = "Odrzucono zgłoszenie. Zatwierdzone dane istniejącej postaci pozostają bez zmian.";

        return RedirectToAction(nameof(Index), new { sortOrder = "wymaga_akcji" });
    }
    // Zatwierdza dodanie przypisania albo usuwa przypisanie po akceptacji wniosku o usunięcie.
    [HttpPost]
    [Authorize(Roles = "Admin")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ZatwierdzPrzypisanie(int postacId, int zasobId)
    {
        var relacja = await _context.PostacieZasobow
            .FirstOrDefaultAsync(pz => pz.PostacId == postacId && pz.ZasobCyfrowyId == zasobId);
        var postac = await _context.Postacie.FirstOrDefaultAsync(p => p.Id == postacId);
        bool zasobZatwierdzony = await _context.ZasobyCyfrowe.AnyAsync(z =>
            z.Id == zasobId && z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony);

        if (relacja != null && postac?.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony && zasobZatwierdzony)
        {
            if (relacja.CzyOczekujeNaUsuniecie)
            {
                _context.PostacieZasobow.Remove(relacja);
                TempData["SuccessMessage"] = "Zatwierdzono usunięcie przypisania.";
            }
            else if (relacja.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy)
            {
                relacja.StatusPrzypisania = Inzynierka.Models.StatusZasobu.Zatwierdzony;
                TempData["SuccessMessage"] = "Pomyślnie zatwierdzono przypisanie do zasobu.";
            }
            await _context.SaveChangesAsync();
            _indeksWyszukiwania.UniewaznijPostacie();
        }

        return RedirectToAction(nameof(Weryfikuj), new { id = postacId });
    }
    // Przygotowuje porównanie aktualnych danych z oczekującą propozycją i przypisaniami.
    [HttpGet]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Moderuj(int id) // id to ID z tabeli EdycjaPostaci
    {
        var edycja = await _context.EdycjePostaci
            .Include(e => e.Postac)
            .FirstOrDefaultAsync(e => e.Id == id);

        if (edycja == null || edycja.Postac == null ||
            edycja.Status != Inzynierka.Models.StatusZasobu.Oczekujacy) return NotFound();

        var vm = new Inzynierka.ViewModels.ModeracjaEdycjiPostaciViewModel
        {
            EdycjaId = edycja.Id,
            PostacId = edycja.PostacId,
            AktualneImieINazwisko = edycja.Postac.ImieINazwisko,
            ProponowaneImieINazwisko = edycja.ProponowaneImieINazwisko,
            AktualnyOpis = edycja.Postac.Opis,
            ProponowanyOpis = edycja.ProponowanyOpis,
            AktualnaSciezkaZdjecia = edycja.Postac.SciezkaZdjecia,
            ProponowanaSciezkaZdjecia = edycja.ProponowanaSciezkaZdjecia,
            StanBiezacyImieINazwisko = edycja.Postac.ImieINazwisko,
            StanBiezacyOpis = edycja.Postac.Opis,
            StanBiezacySciezkaZdjecia = edycja.Postac.SciezkaZdjecia,
            BazoweImieINazwisko = edycja.BazoweImieINazwisko,
            BazowyOpis = edycja.BazowyOpis,
            BazowaSciezkaZdjecia = edycja.BazowaSciezkaZdjecia,
            CzyStanBazowyZnany = edycja.BazoweImieINazwisko != null,
            KonfliktNazwy = edycja.BazoweImieINazwisko != null &&
                edycja.BazoweImieINazwisko != edycja.Postac.ImieINazwisko &&
                edycja.ProponowaneImieINazwisko != null && edycja.ProponowaneImieINazwisko != edycja.Postac.ImieINazwisko,
            KonfliktOpisu = edycja.BazoweImieINazwisko != null &&
                edycja.BazowyOpis != edycja.Postac.Opis && edycja.ProponowanyOpis != null &&
                (edycja.ProponowanyOpis.Length == 0 ? null : edycja.ProponowanyOpis) != edycja.Postac.Opis,
            KonfliktZdjecia = edycja.BazoweImieINazwisko != null &&
                edycja.BazowaSciezkaZdjecia != edycja.Postac.SciezkaZdjecia &&
                edycja.ProponowanaSciezkaZdjecia != null && edycja.ProponowanaSciezkaZdjecia != edycja.Postac.SciezkaZdjecia
        };

        vm.OczekujacePrzypisania = await _context.PostacieZasobow
            .Where(pz => pz.PostacId == edycja.PostacId &&
                (pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy || pz.CzyOczekujeNaUsuniecie))
            .OrderBy(pz => pz.ZasobCyfrowy.Tytul)
            .Select(pz => new Inzynierka.ViewModels.OczekujacePrzypisaniePostaciViewModel
            {
                ZasobId = pz.ZasobCyfrowyId,
                TytulZasobu = pz.ZasobCyfrowy.Tytul,
                Rola = pz.Rola,
                CzyUsuniecie = pz.CzyOczekujeNaUsuniecie
            })
            .ToListAsync();

        ViewBag.PodgladProponowanegoZdjecia = edycja.ProponowanaSciezkaZdjecia?.StartsWith(OczekujaceZdjeciePrefix) == true
            ? Url.Action(nameof(PodgladEdycji), new { id = edycja.Id })
            : edycja.ProponowanaSciezkaZdjecia;

        return View(vm);
    }

    // Zapisuje wybrane zmiany postaci i decyzje o przypisaniach w ramach moderacji.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Moderuj(Inzynierka.ViewModels.ModeracjaEdycjiPostaciViewModel model)
    {
        var edycja = await _context.EdycjePostaci.FindAsync(model.EdycjaId);
        var postac = await _context.Postacie.FindAsync(model.PostacId);

        if (edycja == null || postac == null ||
            edycja.Status != Inzynierka.Models.StatusZasobu.Oczekujacy || edycja.PostacId != postac.Id)
            return NotFound();

        // Przerywa zapis, jeśli stan zmienił się już po wyświetleniu formularza moderatorowi.
        if (!string.Equals(model.StanBiezacyImieINazwisko, postac.ImieINazwisko, StringComparison.Ordinal) ||
            !string.Equals(model.StanBiezacyOpis ?? string.Empty, postac.Opis ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(model.StanBiezacySciezkaZdjecia ?? string.Empty, postac.SciezkaZdjecia ?? string.Empty, StringComparison.Ordinal))
        {
            TempData["ErrorMessage"] = "Dane postaci zmieniły się od otwarcia formularza. Odśwież porównanie i podejmij decyzję ponownie.";
            return RedirectToAction(nameof(Moderuj), new { id = model.EdycjaId });
        }

        bool zastosowanoZmiane = false;
        bool zastosowanoZmianeEdycji = false;
        if (model.ZastosujImieINazwisko && edycja.ProponowaneImieINazwisko != null)
        {
            postac.ImieINazwisko = edycja.ProponowaneImieINazwisko;
            zastosowanoZmiane = true;
            zastosowanoZmianeEdycji = true;
        }

        if (model.ZastosujOpis && edycja.ProponowanyOpis != null)
        {
            postac.Opis = edycja.ProponowanyOpis.Length == 0 ? null : edycja.ProponowanyOpis;
            zastosowanoZmiane = true;
            zastosowanoZmianeEdycji = true;
        }

        string? stareZdjecie = postac.SciezkaZdjecia;
        string? stareIdZdjecia = postac.IdZdjeciaZewnetrznego;
        if (model.ZastosujZdjecie && !string.IsNullOrWhiteSpace(edycja.ProponowanaSciezkaZdjecia))
        {
            var opublikowane = await _magazynZdjec.OpublikujAsync(edycja.ProponowanaSciezkaZdjecia);
            postac.SciezkaZdjecia = opublikowane.Sciezka;
            postac.IdZdjeciaZewnetrznego = opublikowane.PublicId;
            zastosowanoZmiane = true;
            zastosowanoZmianeEdycji = true;
        }

        // Przyjmujemy tylko oczekujące decyzje o przypisaniach tej postaci.
        var decyzje = model.DecyzjePrzypisan ?? new Dictionary<int, string>();
        var wybraneZasobyIds = decyzje.Keys.Distinct().ToList();
        if (wybraneZasobyIds.Count > 0)
        {
            var wybranePrzypisania = await _context.PostacieZasobow
                .Include(pz => pz.ZasobCyfrowy)
                .Where(pz => pz.PostacId == postac.Id && wybraneZasobyIds.Contains(pz.ZasobCyfrowyId) &&
                    (pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy || pz.CzyOczekujeNaUsuniecie))
                .ToListAsync();

            foreach (var przypisanie in wybranePrzypisania)
            {
                if (!decyzje.TryGetValue(przypisanie.ZasobCyfrowyId, out var decyzja))
                    continue;

                if (decyzja == "zatwierdz" && przypisanie.CzyOczekujeNaUsuniecie)
                {
                    _context.PostacieZasobow.Remove(przypisanie);
                    zastosowanoZmiane = true;
                }
                else if (decyzja == "zatwierdz" && przypisanie.ZasobCyfrowy?.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
                {
                    przypisanie.StatusPrzypisania = Inzynierka.Models.StatusZasobu.Zatwierdzony;
                    zastosowanoZmiane = true;
                }
                else if (decyzja == "odrzuc" && przypisanie.CzyOczekujeNaUsuniecie)
                {
                    przypisanie.CzyOczekujeNaUsuniecie = false;
                    zastosowanoZmiane = true;
                }
                else if (decyzja == "odrzuc" && przypisanie.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy)
                {
                    _context.PostacieZasobow.Remove(przypisanie);
                    zastosowanoZmiane = true;
                }
            }
        }
        if (!zastosowanoZmiane)
        {
            TempData["ErrorMessage"] = "Zaznacz przynajmniej jedną zmianę do zastosowania.";
            return RedirectToAction(nameof(Moderuj), new { id = model.EdycjaId });
        }

        // Zgłoszenie pól postaci zamykamy tylko wtedy, gdy moderator zastosował co najmniej jedno z nich.
        if (zastosowanoZmianeEdycji)
            edycja.Status = Inzynierka.Models.StatusZasobu.Zatwierdzony;

        _context.Update(postac);
        if (zastosowanoZmianeEdycji)
            _context.Update(edycja);
        await _context.SaveChangesAsync();
        _indeksWyszukiwania.UniewaznijPostacie();
        if (zastosowanoZmianeEdycji)
        {
            await UsunOczekujaceZdjecie(edycja.ProponowanaSciezkaZdjecia);
            if (stareZdjecie != postac.SciezkaZdjecia)
                await UsunZapisaneZdjecie(stareZdjecie, stareIdZdjecia);
        }

        TempData["SuccessMessage"] = zastosowanoZmianeEdycji
            ? "Wybrane zmiany postaci i przypisania zostały zastosowane."
            : "Wybrane decyzje o przypisaniach zostały zastosowane. Edycja postaci nadal oczekuje na decyzję.";
        return zastosowanoZmianeEdycji
            ? RedirectToAction(nameof(Index))
            : RedirectToAction(nameof(Moderuj), new { id = edycja.Id });
    }

    // Odrzuca oczekującą edycję i usuwa jej plik tymczasowy, nie zmieniając zatwierdzonych danych.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> OdrzucEdycje(int id)
    {
        var edycja = await _context.EdycjePostaci.FindAsync(id);
        if (edycja == null)
        {
            TempData["ErrorMessage"] = "Nie znaleziono zgłoszonej edycji postaci.";
            return RedirectToAction(nameof(Index));
        }

        if (edycja.Status != Inzynierka.Models.StatusZasobu.Oczekujacy)
        {
            TempData["ErrorMessage"] = "Ta propozycja została już rozpatrzona i nie można jej ponownie odrzucić.";
            return RedirectToAction(nameof(Index));
        }

        string? propozycjaZdjecia = edycja.ProponowanaSciezkaZdjecia;
        _context.EdycjePostaci.Remove(edycja);
        await _context.SaveChangesAsync();
        await UsunOczekujaceZdjecie(propozycjaZdjecia);
        TempData["SuccessMessage"] = "Odrzucono (usunięto) zgłoszoną edycję postaci.";
        return RedirectToAction(nameof(Index));
    }
    // Dodaje postać do ulubionych albo usuwa ją z listy i zwraca wynik dla interfejsu.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize] // Tylko zalogowani mogą dodawać do ulubionych
    public async Task<IActionResult> ToggleUlubione(int postacId, int? zasobCyfrowyId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrEmpty(userId))
        {
            return Json(new { success = false, message = "Musisz być zalogowany." });
        }

        if (!await _context.Postacie.AnyAsync(p =>
                p.Id == postacId && p.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony))
            return Json(new { success = false, message = "Ta postać nie jest dostępna." });

        var maZatwierdzonePrzypisania = await _context.PostacieZasobow
            .AnyAsync(pz => pz.PostacId == postacId &&
                            pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                            !pz.CzyOczekujeNaUsuniecie &&
                            pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony);

        if (zasobCyfrowyId.HasValue)
        {
            var przypisanieJestDostepne = await _context.PostacieZasobow
                .AnyAsync(pz => pz.PostacId == postacId &&
                                pz.ZasobCyfrowyId == zasobCyfrowyId.Value &&
                                pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                                !pz.CzyOczekujeNaUsuniecie &&
                                pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony);
            if (!przypisanieJestDostepne)
                return Json(new { success = false, message = "Wybrane przypisanie postaci nie jest dostępne." });
        }
        else if (maZatwierdzonePrzypisania)
        {
            return Json(new { success = false, message = "Wybierz zasób, z którego postać ma być dodana do ulubionych." });
        }

        var istniejaceUlubione = await _context.UlubionePostacie
            .Where(u => u.PostacId == postacId &&
                        u.UzytkownikId == userId &&
                        u.ZasobCyfrowyId == zasobCyfrowyId)
            .ToListAsync();

        bool czyDodano;

        if (istniejaceUlubione.Count > 0)
        {
            _context.UlubionePostacie.RemoveRange(istniejaceUlubione);
            czyDodano = false;
        }
        else
        {
            var noweUlubione = new UlubionaPostac
            {
                PostacId = postacId,
                UzytkownikId = userId,
                ZasobCyfrowyId = zasobCyfrowyId,
                DataDodania = DateTime.UtcNow
            };
            _context.UlubionePostacie.Add(noweUlubione);
            czyDodano = true;
        }

        await _context.SaveChangesAsync();
        _indeksWyszukiwania.UniewaznijPostacie();

        // Zwracamy wynik w formacie JSON dla naszego skryptu AJAX na stronie
        return Json(new { success = true, isFavorite = czyDodano });
    }
    // Wyświetla ranking zatwierdzonych postaci powiązanych z zatwierdzonymi zasobami kategorii.
    public async Task<IActionResult> Ranking(string kategoria = "GRA", int page = 1)
    {
        const int pageSize = 50;
        page = Math.Max(1, page);
        ViewBag.Kategoria = kategoria.ToUpper();

        var rankingQuery = _context.Postacie
            .Include(p => p.UlubionePostacie.Where(u =>
                u.PrzypisaniePostaci != null &&
                u.PrzypisaniePostaci.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                !u.PrzypisaniePostaci.CzyOczekujeNaUsuniecie &&
                u.PrzypisaniePostaci.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                u.PrzypisaniePostaci.ZasobCyfrowy.Kategoria.Nazwa.ToUpper() == kategoria.ToUpper()))
            .Include(p => p.PostaciZasobow.Where(pz =>
                pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                pz.ZasobCyfrowy.Kategoria.Nazwa.ToUpper() == kategoria.ToUpper()))
                .ThenInclude(pz => pz.ZasobCyfrowy)
                    .ThenInclude(z => z.Kategoria)
            // Ranking uwzględnia wyłącznie zatwierdzone postacie i zatwierdzone przypisania.
            .Where(p => p.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                        p.PostaciZasobow.Any(pz =>
                            pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                            pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                            pz.ZasobCyfrowy.Kategoria.Nazwa.ToUpper() == kategoria.ToUpper()))
            .OrderByDescending(p => _context.UlubionePostacie
                .Where(u => u.PostacId == p.Id &&
                            u.PrzypisaniePostaci != null &&
                            u.PrzypisaniePostaci.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                            !u.PrzypisaniePostaci.CzyOczekujeNaUsuniecie &&
                            u.PrzypisaniePostaci.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                            u.PrzypisaniePostaci.ZasobCyfrowy.Kategoria.Nazwa.ToUpper() == kategoria.ToUpper())
                .Select(u => u.UzytkownikId)
                .Distinct()
                .Count())
            ;

        var totalItems = await rankingQuery.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalItems / (double)pageSize));
        page = Math.Min(page, totalPages);
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        var postacie = await rankingQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return View(postacie);
    }

    // Zwraca dopasowane postacie dla wyszukiwarki, uwzględniając nazwy i powiązane zasoby.
    [HttpGet]
    public async Task<IActionResult> SearchCharacterSuggestions(string term, string kategoria = "GRA")
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length < 2)
        {
            return Json(new List<object>());
        }

        var termLower = term.Trim().ToLower();
        var slowaFrazy = termLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool wszystkieKategorie = string.Equals(kategoria, "ALL", StringComparison.OrdinalIgnoreCase);

        var wszystkiePostacie = await _indeksWyszukiwania.PobierzPostacieAsync();

        var wynikiZPunktacja = wszystkiePostacie
            .Where(p => p.Zasoby.Any(z => wszystkieKategorie ||
                string.Equals(z.Kategoria, kategoria, StringComparison.OrdinalIgnoreCase)))
            .Select(p => new {
                Postac = p,
                PunktyImie = ObliczTrafienie(p.Nazwa.ToLowerInvariant(), termLower, slowaFrazy),
                PunktyGra = p.Zasoby
                    .Where(z => wszystkieKategorie || string.Equals(z.Kategoria, kategoria, StringComparison.OrdinalIgnoreCase))
                    .Select(z => ObliczTrafienie(z.Tytul.ToLowerInvariant(), termLower, slowaFrazy))
                    .DefaultIfEmpty(0).Max()
            })
            .Select(x => new {
                x.Postac,
                Wynik = Math.Max(x.PunktyImie, x.PunktyGra)
            })
            .OrderByDescending(x => x.Wynik)
            .ThenByDescending(x => x.Postac.LiczbaUlubionych)
            .Take(5)
            .Select(x => new {
                id = x.Postac.Id,
                tytul = x.Postac.Nazwa,
                gra = x.Postac.Zasoby.FirstOrDefault(z =>
                    wszystkieKategorie || string.Equals(z.Kategoria, kategoria, StringComparison.OrdinalIgnoreCase))?.Tytul,
                okladka = x.Postac.SciezkaZdjecia ?? "/images/default_cover.png"
            })
            .ToList();

        return Json(wynikiZPunktacja);
    }


    // Ocenia zgodność tekstu z zapytaniem, uwzględniając pełne dopasowania, fragmenty i literówki.
    private int ObliczTrafienie(string tekst, string pelnaFraza, string[] slowaFrazy)
    {
        if (string.IsNullOrWhiteSpace(tekst)) return 0;

        int punkty = 0;

        // 1. Idealne trafienie
        if (tekst.Contains(pelnaFraza))
        {
            punkty += 100;
            if (tekst.StartsWith(pelnaFraza)) punkty += 50;
            return punkty;
        }

        var slowaTekstu = tekst.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // 2. Oceniamy każde wpisane słowo
        foreach (var sf in slowaFrazy)
        {
            int najlepszyWynikSlowa = 0;

            foreach (var st in slowaTekstu)
            {
                if (st == sf)
                {
                    najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, 50);
                }
                else
                {
                    bool znalezionoMocne = false;

                    // Sprawdzamy czy to prawdziwa literówka
                    if (st.Length >= 3 && sf.Length >= 3)
                    {
                        int dystans = ObliczDystans(st, sf);
                        int maxBledow = sf.Length >= 5 ? 2 : 1;

                        if (dystans <= maxBledow)
                        {
                            najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, 40); // 40 punktów dla literówki
                            znalezionoMocne = true;
                        }
                    }

                    if (!znalezionoMocne)
                    {
                        // Sprawdzamy, czy to fragment większego słowa
                        if (st.Contains(sf) || sf.Contains(st))
                        {
                            najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, 20); // 20 punktów za fragment
                        }
                        else
                        {
                            // Przyznaje niewielki wynik za wspólne znaki, gdy nie znaleziono silniejszego dopasowania.
                            int wspolne = st.Intersect(sf).Count();
                            // Dajemy mikro-punkty (od 1 do maksymalnie kilku). 
                            // To nigdy nie wyprzedzi fragmentu (20 pkt) ani literówki (40 pkt), 
                            // ale sprawi, że podobnie brzmiące bzdury wylecą wyżej niż nic nie znaczące!
                            if (wspolne > 0)
                            {
                                najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, wspolne);
                            }
                        }
                    }
                }
            }

            punkty += najlepszyWynikSlowa;
        }

        return punkty;
    }
    // Oblicza minimalną liczbę operacji potrzebnych do przekształcenia jednego słowa w drugie.
    private int ObliczDystans(string a, string b)
    {
        if (string.IsNullOrEmpty(a)) return string.IsNullOrEmpty(b) ? 0 : b.Length;
        if (string.IsNullOrEmpty(b)) return a.Length;

        int n = a.Length;
        int m = b.Length;
        int[,] d = new int[n + 1, m + 1];

        for (int i = 0; i <= n; d[i, 0] = i++) { }
        for (int j = 0; j <= m; d[0, j] = j++) { }

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = (b[j - 1] == a[i - 1]) ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }
        return d[n, m];
    }

    // Waliduje format i rozmiar pliku, a następnie zapisuje zdjęcie w magazynie oczekujących.
    private async Task<string> ZapiszOczekujaceZdjecie(IFormFile plik)
    {
        if (plik.Length > MaksymalnyRozmiarZdjecia)
            throw new InvalidDataException("Zdjęcie może mieć maksymalnie 5 MB.");

        await using var strumien = new MemoryStream();
        await plik.CopyToAsync(strumien);
        byte[] dane = strumien.ToArray();
        string? rozszerzenie = RozpoznajRozszerzenieZdjecia(dane);
        if (rozszerzenie == null)
            throw new InvalidDataException("Wybierz prawidłowy plik PNG, JPEG, GIF, BMP lub WebP.");

        await using var strumienDanych = new MemoryStream(dane);
        return await _magazynZdjec.ZapiszOczekujaceAsync(strumienDanych, plik.FileName, rozszerzenie);
    }

    // Usuwa plik tymczasowy używany przez niezatwierdzone zgłoszenie.
    private async Task UsunOczekujaceZdjecie(string? sciezka)
    {
        await _magazynZdjec.UsunOczekujaceAsync(sciezka);
    }

    // Usuwa opublikowane zdjęcie z magazynu zewnętrznego
    private async Task UsunZapisaneZdjecie(string? sciezka, string? idZewnetrzny)
    {
        if (!string.IsNullOrWhiteSpace(idZewnetrzny))
        {
            await _magazynZdjec.UsunOpublikowaneAsync(idZewnetrzny);
        }
    }

    // Odtwarza formularz edycji z danymi postaci po nieudanej walidacji.
    private async Task<IActionResult> WidokEdycjiZBledami(Postac postacFormularz, int id, string? returnUrl)
    {
        bool administrator = User.IsInRole("Admin");
        var postac = await _context.Postacie
            .Include(p => p.PostaciZasobow.Where(pz => administrator ||
                (pz.ZasobCyfrowy.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony &&
                 (pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Zatwierdzony ||
                  pz.StatusPrzypisania == Inzynierka.Models.StatusZasobu.Oczekujacy ||
                  pz.CzyOczekujeNaUsuniecie))))
                .ThenInclude(pz => pz.ZasobCyfrowy)
            .FirstOrDefaultAsync(p => p.Id == id);
        if (postac == null) return NotFound();

        postacFormularz.SciezkaZdjecia = postac.SciezkaZdjecia;
        postacFormularz.PostaciZasobow = postac.PostaciZasobow;
        ViewBag.ReturnUrl = BezpiecznyAdresPowrotu(returnUrl);
        return View("Edit", postacFormularz);
    }

    // Ogranicza adres powrotu do ścieżek lokalnych aplikacji.
    private string? BezpiecznyAdresPowrotu(string? returnUrl)
    {
        return Url.IsLocalUrl(returnUrl) ? returnUrl : null;
    }

    // Tworzy oczekującą propozycję tylko wtedy, gdy użytkownik zmienił co najmniej jedno pole.
    private bool DodajPropozycjeEdycji(Postac postac, Postac formularz, string? proponowaneZdjecie)
    {
        var edycja = new EdycjaPostaci
        {
            PostacId = postac.Id,
            UzytkownikId = User.FindFirstValue(ClaimTypes.NameIdentifier),
            Status = Inzynierka.Models.StatusZasobu.Oczekujacy,
            DataZgloszenia = DateTime.UtcNow,
            ProponowaneImieINazwisko = formularz.ImieINazwisko == postac.ImieINazwisko ? null : formularz.ImieINazwisko,
            ProponowanyOpis = formularz.Opis == postac.Opis ? null : formularz.Opis ?? string.Empty,
            ProponowanaSciezkaZdjecia = proponowaneZdjecie,
            BazoweImieINazwisko = postac.ImieINazwisko,
            BazowyOpis = postac.Opis,
            BazowaSciezkaZdjecia = postac.SciezkaZdjecia
        };

        if (edycja.ProponowaneImieINazwisko == null && edycja.ProponowanyOpis == null && proponowaneZdjecie == null)
            return false;

        _context.EdycjePostaci.Add(edycja);
        return true;
    }

    // Ogranicza rolę przypisania do wartości obsługiwanych przez aplikację.
    private static string PoprawnaRola(string? rola) => rola switch
    {
        "Main" or "Main (Główna)" => "Main (Główna)",
        "Supporting" or "Supporting (Poboczna)" => "Supporting (Poboczna)",
        "Guest" or "Guest (Gościnna)" => "Guest (Gościnna)",
        _ => "Main (Główna)"
    };

    // Rozpoznaje format zdjęcia na podstawie sygnatury danych, a nie samej nazwy pliku.
    private static string? RozpoznajRozszerzenieZdjecia(byte[] dane)
    {
        if (dane.Length >= 8 && dane.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
        if (dane.Length >= 3 && dane[0] == 0xFF && dane[1] == 0xD8 && dane[2] == 0xFF) return ".jpg";
        if (dane.Length >= 6 && System.Text.Encoding.ASCII.GetString(dane, 0, 3) == "GIF") return ".gif";
        if (dane.Length >= 2 && dane[0] == (byte)'B' && dane[1] == (byte)'M') return ".bmp";
        if (dane.Length >= 12 && System.Text.Encoding.ASCII.GetString(dane, 0, 4) == "RIFF" &&
            System.Text.Encoding.ASCII.GetString(dane, 8, 4) == "WEBP") return ".webp";
        return null;
    }

}

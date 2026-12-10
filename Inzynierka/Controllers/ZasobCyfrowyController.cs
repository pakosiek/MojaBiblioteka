using Inzynierka.Data;
using Inzynierka.Models;
using Inzynierka.Services;
using Inzynierka.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Inzynierka.Controllers
{
    public class ZasobCyfrowyController : Controller
    {
        private static readonly HashSet<string> KategorieAktywne = new(StringComparer.OrdinalIgnoreCase)
        {
            "GRA", "FILM", "SERIAL", "KSIAZKA", "MUZYKA"
        };

        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IndeksWyszukiwaniaPostaci _indeksWyszukiwania;
        private readonly MagazynZdjecCloudinary _magazynZdjec;
        private readonly ILogger<ZasobCyfrowyController> _logger;

        public ZasobCyfrowyController(
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            IndeksWyszukiwaniaPostaci indeksWyszukiwania,
            MagazynZdjecCloudinary magazynZdjec,
            ILogger<ZasobCyfrowyController> logger)
        {
            _context = context;
            _userManager = userManager;
            _indeksWyszukiwania = indeksWyszukiwania;
            _magazynZdjec = magazynZdjec;
            _logger = logger;
        }

        // GET: ZasobCyfrowy
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Index(int strona = 1)
        {
            const int rozmiarStrony = 20;
            strona = Math.Max(1, strona);
            var zasoby = _context.ZasobyCyfrowe
                .Include(z => z.Kategoria)
                .Include(z => z.ZasobNadrzedny)
                .Include(z => z.Uzytkownik)
                .OrderByDescending(z => z.Status == StatusZasobu.Oczekujacy)
                .ThenByDescending(z => z.Id);
            var liczbaZasobow = await zasoby.CountAsync();
            ViewBag.Strona = strona;
            ViewBag.LiczbaStron = Math.Max(1, (int)Math.Ceiling(liczbaZasobow / (double)rozmiarStrony));
            ViewBag.OczekujaceEdycje = await _context.EdycjeZasobow
                .Include(e => e.ZasobCyfrowy).Include(e => e.Uzytkownik)
                .Where(e => e.Status == StatusZasobu.Oczekujacy).ToListAsync();
            return View(await zasoby.Skip((strona - 1) * rozmiarStrony).Take(rozmiarStrony).ToListAsync());
        }

        // GET: ZasobCyfrowy/Details/5
        [AllowAnonymous]
        public async Task<IActionResult> Details(int? id, int strona = 1)
        {
            if (id == null) return NotFound();

            var zasobCyfrowy = await _context.ZasobyCyfrowe
                .Include(z => z.Kategoria)
                .Include(z => z.ZasobNadrzedny)
                .Include(z => z.GatunkiZasobu).ThenInclude(gz => gz.Gatunek)
                .Include(z => z.CechyZasobu).ThenInclude(cz => cz.CechaKategorii)
                .Include(z => z.PostaciZasobu.Where(pz => pz.Postac.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony))
                    .ThenInclude(pz => pz.Postac)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (zasobCyfrowy == null ||
                (zasobCyfrowy.Status != StatusZasobu.Zatwierdzony && !User.IsInRole("Admin")))
                return NotFound();

            ViewBag.PodgladOkladki = UtworzPodgladOkladki(zasobCyfrowy.SciezkaOkladki);

            // --- PAGINACJA KOMENTARZY ---
            int limitKomentarzy = 5;

            // Pobieramy TYLKO główne wątki. Sortujemy po popularności (łapki w górę), a w przypadku remisu - najnowsze na górze.
            var queryGlowne = _context.Komentarze
                .Where(k => k.ZasobCyfrowyId == id && k.KomentarzNadrzednyId == null && !k.CzyUkryty)
                // Sortuje po łącznej sumie wszystkich oddanych głosów na dany komentarz
                .OrderByDescending(k => k.Reakcje.Count)
                .ThenByDescending(k => k.DataDodania);

            // Wyliczamy strony dla paginacji
            int totalGlowne = await queryGlowne.CountAsync();
            ViewBag.TotalPages = (int)Math.Ceiling(totalGlowne / (double)limitKomentarzy);
            ViewBag.CurrentPage = strona;

            // Pobieramy 5 głównych wątków dla aktualnej strony
            var pobraneGlowne = await queryGlowne
                .Include(k => k.Uzytkownik)
                .Include(k => k.Reakcje)
                .Skip((strona - 1) * limitKomentarzy)
                .Take(limitKomentarzy)
                .ToListAsync();

            var wyselekcjonowaneKomentarze = new List<Komentarz>();
            wyselekcjonowaneKomentarze.AddRange(pobraneGlowne);

            var liczbyOdpowiedzi = new Dictionary<int, int>();
            foreach (var komentarz in pobraneGlowne)
            {
                var najlepszaOdpowiedz = await _context.Komentarze
                    .Where(k => k.KomentarzNadrzednyId == komentarz.Id && !k.CzyUkryty)
                    .OrderByDescending(k => k.Reakcje.Count(r => r.CzyPozytywna))
                    .ThenByDescending(k => k.DataDodania)
                    .Include(k => k.Uzytkownik)
                    .Include(k => k.Reakcje)
                    .FirstOrDefaultAsync();
                if (najlepszaOdpowiedz != null)
                {
                    wyselekcjonowaneKomentarze.Add(najlepszaOdpowiedz);
                    liczbyOdpowiedzi[najlepszaOdpowiedz.Id] = await _context.Komentarze
                        .CountAsync(k => k.KomentarzNadrzednyId == najlepszaOdpowiedz.Id && !k.CzyUkryty);
                }
                liczbyOdpowiedzi[komentarz.Id] = await _context.Komentarze
                    .CountAsync(k => k.KomentarzNadrzednyId == komentarz.Id && !k.CzyUkryty);
            }

            zasobCyfrowy.Komentarze = wyselekcjonowaneKomentarze;
            ViewBag.LiczbyOdpowiedzi = liczbyOdpowiedzi;
            ViewBag.ZasobyPodrzedne = await _context.ZasobyCyfrowe
                .Where(z => z.ZasobNadrzednyId == id && z.Status == Inzynierka.Models.StatusZasobu.Zatwierdzony)
                .ToListAsync();

            var srednia = await _context.Oceny
                .Where(o => o.ZasobCyfrowyId == id && o.Wartosc > 0)
                .AverageAsync(o => (double?)o.Wartosc);

            ViewBag.SredniaOcen = srednia.HasValue ? Math.Round(srednia.Value, 2).ToString("0.00") : "N/A";

            ViewBag.OcenaUzytkownika = 0;
            ViewBag.StatusUzytkownika = 0;
            ViewBag.CzyNaLiscieUzytkownika = false;

            if (User.Identity?.IsAuthenticated == true)
            {
                var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
                var ocenaUsera = await _context.Oceny
                    .FirstOrDefaultAsync(o => o.ZasobCyfrowyId == id && o.UzytkownikId == userId);

                if (ocenaUsera != null)
                {
                    ViewBag.OcenaUzytkownika = ocenaUsera.Wartosc;
                    ViewBag.StatusUzytkownika = ocenaUsera.Status;
                    ViewBag.CzyNaLiscieUzytkownika = true;
                }
            }

            return View(zasobCyfrowy);
        }

        // GET: ZasobCyfrowy/Create
        [Authorize]
        public IActionResult Create()
        {
            ViewBag.KategorieList = PobierzKategorieDoDodawania();
            ViewBag.ZasobNadrzednyTytul = null;

            return View(new ZasobCyfrowy());
        }

        // POST: ZasobCyfrowy/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize]
        public async Task<IActionResult> Create(
            [Bind("Id,Tytul,TytulyAlternatywne,Opis,KategoriaId,ZasobNadrzednyId")] ZasobCyfrowy zasobCyfrowy,
            int[] WybraneGatunki,
            Dictionary<int, string[]> WartosciCech,
            IFormFile? okladka)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userId == null) return Challenge();
            zasobCyfrowy.UzytkownikId = userId;
            zasobCyfrowy.Status = Inzynierka.Models.StatusZasobu.Oczekujacy;

            ModelState.Remove("Kategoria");
            ModelState.Remove("ZasobNadrzedny");
            ModelState.Remove("GatunkiZasobu");
            ModelState.Remove("CechyZasobu");
            ModelState.Remove("Uzytkownik");
            ModelState.Remove("UzytkownikId");

            await WalidujSzczegolyZasobu(zasobCyfrowy, WybraneGatunki, WartosciCech);

            if (ModelState.IsValid)
            {
                string? oczekujacaOkladka = null;
                if (okladka is { Length: > 0 })
                {
                    try
                    {
                        oczekujacaOkladka = await ZapiszOczekujacaOkladke(okladka);
                        zasobCyfrowy.SciezkaOkladki = oczekujacaOkladka;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
                    {
                        ModelState.AddModelError("okladka", ex.Message);
                    }
                }

                if (!ModelState.IsValid)
                {
                    ViewBag.KategorieList = PobierzKategorieDoDodawania();
                    await UstawWybranyZasobNadrzedny(zasobCyfrowy.ZasobNadrzednyId);
                    return View(zasobCyfrowy);
                }

                if (WybraneGatunki != null && WybraneGatunki.Length > 0)
                {
                    foreach (var gatunekId in WybraneGatunki)
                    {
                        zasobCyfrowy.GatunkiZasobu.Add(new GatunekZasobuCyfrowego { GatunekId = gatunekId });
                    }
                }

                if (WartosciCech != null && WartosciCech.Count > 0)
                {
                    foreach (var cecha in WartosciCech)
                    {
                        var czysteWartosci = cecha.Value.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
                        if (czysteWartosci.Length > 0)
                        {
                            zasobCyfrowy.CechyZasobu.Add(new CechaKategoriiZasobuCyfrowego
                            {
                                CechaKategoriiId = cecha.Key,
                                Wartosc = string.Join(",", czysteWartosci)
                            });
                        }
                    }
                }

                _context.Add(zasobCyfrowy);
                try
                {
                    await _context.SaveChangesAsync();
                }
                catch
                {
                    await BezpiecznieUsunOczekujacaOkladke(oczekujacaOkladka);
                    throw;
                }
                TempData["SuccessMessage"] = "Zgłoszenie nowego zasobu zostało wysłane i oczekuje na zatwierdzenie przez administratora.";
                return RedirectToAction("Index", "Home");
            }

            ViewBag.KategorieList = PobierzKategorieDoDodawania();
            await UstawWybranyZasobNadrzedny(zasobCyfrowy.ZasobNadrzednyId);
            return View(zasobCyfrowy);
        }

        // GET: ZasobCyfrowy/Edit/5
        [Authorize]
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var zasobCyfrowy = await _context.ZasobyCyfrowe
                .Include(z => z.GatunkiZasobu)
                .Include(z => z.CechyZasobu)
                .Include(z => z.ZasobNadrzedny)
                .Include(z => z.PostaciZasobu).ThenInclude(pz => pz.Postac)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (zasobCyfrowy == null || (!User.IsInRole("Admin") && zasobCyfrowy.Status != StatusZasobu.Zatwierdzony)) return NotFound();

            ViewBag.KategorieList = new SelectList(_context.Kategorie, "KategoriaId", "Nazwa", zasobCyfrowy.KategoriaId);
            ViewBag.ZasobNadrzednyTytul = zasobCyfrowy.ZasobNadrzedny?.Tytul;
            ViewBag.PodgladBiezacejOkladki = UtworzPodgladOkladki(zasobCyfrowy.SciezkaOkladki);
            return View(zasobCyfrowy);
        }

        // POST: ZasobCyfrowy/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize]
        public async Task<IActionResult> Edit(int id,
            [Bind("Id,Tytul,TytulyAlternatywne,Opis,Status,KategoriaId,UzytkownikId,ZasobNadrzednyId")] ZasobCyfrowy zasobCyfrowy,
            int[] WybraneGatunki,
            Dictionary<int, string[]> WartosciCech,
            IFormFile? okladka,
            bool CzyPrzeslanoGatunki = false,
            bool CzyPrzeslanoCechy = false)
        {
            if (id != zasobCyfrowy.Id) return NotFound();

            ModelState.Remove("Kategoria");
            ModelState.Remove("Uzytkownik");
            ModelState.Remove("ZasobNadrzedny");
            ModelState.Remove("GatunkiZasobu");
            ModelState.Remove("CechyZasobu");

            ModelState.Remove("UzytkownikId");
            ModelState.Remove("PostaciZasobu");
            ModelState.Remove("Oceny");
            ModelState.Remove("Komentarze");
            ModelState.Remove("Linki");
            ModelState.Remove("SlowaKluczowe");
            ModelState.Remove("ZgloszeniaNaduzycia");

            await WalidujSzczegolyZasobu(zasobCyfrowy, WybraneGatunki, WartosciCech, id);

            if (ModelState.IsValid)
            {
                string? oczekujacaOkladka = null;
                try
                {
                    var zasobWBazie = await _context.ZasobyCyfrowe
                        .Include(z => z.GatunkiZasobu)
                        .Include(z => z.CechyZasobu)
                        .Include(z => z.PostaciZasobu)
                        .FirstOrDefaultAsync(z => z.Id == id);
                    if (zasobWBazie == null) return NotFound();
                    if (!User.IsInRole("Admin") && zasobWBazie.Status != StatusZasobu.Zatwierdzony)
                        return NotFound();

                    var stanBazowyJson = SerializujStanZasobu(zasobWBazie);

                    bool proponujeZasobNadrzedny = zasobWBazie.ZasobNadrzednyId != zasobCyfrowy.ZasobNadrzednyId;
                    if (proponujeZasobNadrzedny && zasobCyfrowy.ZasobNadrzednyId.HasValue &&
                        !await CzyMoznaUstawicZasobNadrzedny(id, zasobCyfrowy.ZasobNadrzednyId.Value))
                    {
                        TempData["ErrorMessage"] = "Zasób nadrzędny musi być zatwierdzony i nie może tworzyć pętli w hierarchii.";
                        return RedirectToAction(nameof(Edit), new { id });
                    }

                    if (okladka is { Length: > 0 })
                    {
                        oczekujacaOkladka = await ZapiszOczekujacaOkladke(okladka);
                    }

                    string? proponowaneGatunki = CzyPrzeslanoGatunki
                        ? string.Join(",", (WybraneGatunki ?? Array.Empty<int>()).Distinct().OrderBy(x => x))
                        : null;

                    string? proponowaneCechyJson = CzyPrzeslanoCechy
                        ? System.Text.Json.JsonSerializer.Serialize(WartosciCech ?? new Dictionary<int, string[]>())
                        : null;

                    var propozycja = new EdycjaZasobu
                    {
                        ZasobCyfrowyId = zasobWBazie.Id,
                        UzytkownikId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Brak identyfikatora zalogowanego użytkownika."),
                        Status = Inzynierka.Models.StatusZasobu.Oczekujacy,
                        // NAPRAWA: Zmiana na UtcNow dla bazy PostgreSQL
                        DataZgloszenia = DateTime.UtcNow,

                        ProponowanyOpis = zasobCyfrowy.Opis,
                        ProponowaneCechyJson = proponowaneCechyJson,
                        ProponowanyTytul = zasobCyfrowy.Tytul,
                        ProponowaneTytulyAlternatywne = zasobCyfrowy.TytulyAlternatywne,
                        ProponowanaSciezkaOkladki = oczekujacaOkladka,
                        ProponowaneGatunkiIds = proponowaneGatunki,
                        CzyProponujeZasobNadrzedny = proponujeZasobNadrzedny,
                        ProponowanyZasobNadrzednyId = proponujeZasobNadrzedny ? zasobCyfrowy.ZasobNadrzednyId : null,
                        BazowyStanJson = stanBazowyJson
                    };

                    _context.EdycjeZasobow.Add(propozycja);
                    await _context.SaveChangesAsync();

                    TempData["SuccessMessage"] = "Twoja propozycja edycji została wysłana do akceptacji!";
                }
                catch (Exception ex)
                {
                    if (oczekujacaOkladka != null)
                        await BezpiecznieUsunOczekujacaOkladke(oczekujacaOkladka);
                    _logger.LogError(ex, "Nie udało się zapisać propozycji edycji zasobu {ZasobId}.", zasobCyfrowy.Id);
                    TempData["ErrorMessage"] = "Wystąpił błąd podczas zapisywania zgłoszenia. Spróbuj ponownie.";
                }

                return RedirectToAction("Details", new { id = zasobCyfrowy.Id });
            }

            ViewBag.KategorieList = new SelectList(_context.Kategorie, "KategoriaId", "Nazwa", zasobCyfrowy.KategoriaId);
            await UstawWybranyZasobNadrzedny(zasobCyfrowy.ZasobNadrzednyId);
            var okladkaZBazy = await _context.ZasobyCyfrowe.AsNoTracking()
                .Where(z => z.Id == id)
                .Select(z => new { z.SciezkaOkladki, z.IdOkladkiZewnetrznej })
                .FirstOrDefaultAsync();
            zasobCyfrowy.SciezkaOkladki = okladkaZBazy?.SciezkaOkladki;
            zasobCyfrowy.IdOkladkiZewnetrznej = okladkaZBazy?.IdOkladkiZewnetrznej;
            ViewBag.PodgladBiezacejOkladki = UtworzPodgladOkladki(zasobCyfrowy.SciezkaOkladki);
            return View(zasobCyfrowy);
        }

        // GET: ZasobCyfrowy/Delete/5
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();

            var zasobCyfrowy = await _context.ZasobyCyfrowe
                .Include(z => z.Kategoria)
                .Include(z => z.ZasobNadrzedny)
                .Include(z => z.Uzytkownik)
                .Include(z => z.GatunkiZasobu).ThenInclude(gz => gz.Gatunek)
                .Include(z => z.CechyZasobu).ThenInclude(cz => cz.CechaKategorii)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (zasobCyfrowy == null) return NotFound();

            ViewBag.AutorJestAdministratorem = zasobCyfrowy.Uzytkownik != null
                && await _userManager.IsInRoleAsync(zasobCyfrowy.Uzytkownik, "Admin");

            return View(zasobCyfrowy);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ZablokujTworce(int id)
        {
            var zasob = await _context.ZasobyCyfrowe
                .Include(z => z.Uzytkownik)
                .FirstOrDefaultAsync(z => z.Id == id);

            if (zasob?.Uzytkownik == null)
                return NotFound();

            if (await _userManager.IsInRoleAsync(zasob.Uzytkownik, "Admin"))
            {
                TempData["BladModeracji"] = "Nie można zablokować konta administratora.";
                return RedirectToAction(nameof(Delete), new { id });
            }

            if (!zasob.Uzytkownik.CzyZablokowany)
            {
                zasob.Uzytkownik.CzyZablokowany = true;
                await _context.SaveChangesAsync();
                TempData["KomunikatModeracji"] = $"Zablokowano konto {zasob.Uzytkownik.Pseudonim}.";
            }

            return RedirectToAction(nameof(Delete), new { id });
        }

        // GET: ZasobCyfrowy/Moderuj
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Moderuj(int id)
        {
            var edycja = await _context.EdycjeZasobow
                .Include(e => e.ZasobCyfrowy).ThenInclude(z => z.ZasobNadrzedny)
                .Include(e => e.ZasobCyfrowy).ThenInclude(z => z.PostaciZasobu).ThenInclude(pz => pz.Postac)
                .Include(e => e.ZasobCyfrowy).ThenInclude(z => z.CechyZasobu).ThenInclude(cz => cz.CechaKategorii)
                .Include(e => e.ZasobCyfrowy).ThenInclude(z => z.GatunkiZasobu).ThenInclude(gz => gz.Gatunek)
                .FirstOrDefaultAsync(e => e.Id == id);

            if (edycja == null || edycja.ZasobCyfrowy == null ||
                edycja.Status != StatusZasobu.Oczekujacy)
                return NotFound("Nie znaleziono propozycji edycji lub powiązanego zasobu.");

            // 1. Postacie
            ViewBag.AktualnePostacie = edycja.ZasobCyfrowy.PostaciZasobu.Select(pz => pz.Postac.ImieINazwisko).ToList();
            var proponowanePostacie = new List<string>();
            if (edycja.ProponowanePostacieIds != null)
            {
                if (!SprobujParsowacId(edycja.ProponowanePostacieIds, out var noweIds))
                    return BadRequest("Lista proponowanych postaci jest nieprawidłowa.");
                proponowanePostacie = await _context.Postacie.Where(p => noweIds.Contains(p.Id)).Select(p => p.ImieINazwisko).ToListAsync();
            }
            ViewBag.ProponowanePostacie = proponowanePostacie;

            // 2. Gatunki
            ViewBag.AktualneGatunki = edycja.ZasobCyfrowy.GatunkiZasobu.Select(gz => gz.Gatunek.Nazwa).ToList();
            var proponowaneGatunki = new List<string>();
            if (edycja.ProponowaneGatunkiIds != null)
            {
                if (!SprobujParsowacId(edycja.ProponowaneGatunkiIds, out var gatunkiIds))
                    return BadRequest("Lista proponowanych gatunków jest nieprawidłowa.");
                proponowaneGatunki = await _context.Gatunki.Where(g => gatunkiIds.Contains(g.Id)).Select(g => g.Nazwa).ToListAsync();
            }
            ViewBag.ProponowaneGatunki = proponowaneGatunki;

            // 3. Cechy Szczegółowe (Odkodowywanie JSON do widoku)
            var aktualneCechy = new Dictionary<string, string>();
            foreach (var cecha in edycja.ZasobCyfrowy.CechyZasobu)
            {
                aktualneCechy[cecha.CechaKategorii.Nazwa] = cecha.Wartosc;
            }
            ViewBag.AktualneCechy = aktualneCechy;

            var proponowaneCechy = new Dictionary<string, string>();
            if (edycja.ProponowaneCechyJson != null)
            {
                Dictionary<int, string[]>? nowySlownik;
                try
                {
                    nowySlownik = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, string[]>>(edycja.ProponowaneCechyJson);
                }
                catch (System.Text.Json.JsonException)
                {
                    return BadRequest("Proponowane cechy mają nieprawidłowy format.");
                }
                if (nowySlownik != null)
                {
                    foreach (var kvp in nowySlownik)
                    {
                        var nazwaCechy = await _context.CechyKategorii
                            .Where(c => c.Id == kvp.Key)
                            .Select(c => c.Nazwa)
                            .FirstOrDefaultAsync();

                        if (nazwaCechy != null)
                        {
                            var wartosciCzyste = (kvp.Value ?? Array.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
                            if (wartosciCzyste.Any())
                            {
                                proponowaneCechy[nazwaCechy] = string.Join(", ", wartosciCzyste);
                            }
                        }
                    }
                }
            }
            ViewBag.ProponowaneCechy = proponowaneCechy;

            // 4. Podstawowe Dane
            ViewBag.AktualnyTytul = edycja.ZasobCyfrowy.Tytul;
            ViewBag.AktualneTytulyAlternatywne = edycja.ZasobCyfrowy.TytulyAlternatywne;
            ViewBag.AktualnaOkladka = edycja.ZasobCyfrowy.SciezkaOkladki;
            ViewBag.AktualnaOkladkaPodglad = UtworzPodgladOkladki(edycja.ZasobCyfrowy.SciezkaOkladki);
            ViewBag.ProponowanaOkladkaPodglad = UtworzPodgladOkladki(edycja.ProponowanaSciezkaOkladki);

            var viewModel = new ModeracjaEdycjiViewModel
            {
                EdycjaId = edycja.Id,
                ZasobCyfrowyId = edycja.ZasobCyfrowyId,
                StanBiezacyJson = SerializujStanZasobu(edycja.ZasobCyfrowy),
                ProponowaneGatunkiIds = edycja.ProponowaneGatunkiIds,
                ProponowanePostacieIds = edycja.ProponowanePostacieIds,
                AktualnyOpis = edycja.ZasobCyfrowy.Opis,
                ProponowanyOpis = edycja.ProponowanyOpis,
                ProponowanyTytul = edycja.ProponowanyTytul,
                ProponowaneTytulyAlternatywne = edycja.ProponowaneTytulyAlternatywne,
                ProponowanaSciezkaOkladki = edycja.ProponowanaSciezkaOkladki,
                ProponowanyZasobNadrzednyId = edycja.ProponowanyZasobNadrzednyId,
                CzyProponujeZasobNadrzedny = edycja.CzyProponujeZasobNadrzedny,
                AktualnyZasobNadrzedny = edycja.ZasobCyfrowy.ZasobNadrzedny?.Tytul,
                ProponowanyZasobNadrzedny = edycja.ProponowanyZasobNadrzednyId.HasValue
                    ? await _context.ZasobyCyfrowe.Where(z => z.Id == edycja.ProponowanyZasobNadrzednyId.Value).Select(z => z.Tytul).FirstOrDefaultAsync()
                    : null,

                AktualneCechy = aktualneCechy,
                ProponowaneCechy = proponowaneCechy,

                ZastosujOpis = false,
                ZastosujPostacie = false,
                ZastosujTytul = false,
                ZastosujOkladke = false,
                ZastosujGatunki = false,
                ZastosujCechy = false,
                ZastosujZasobNadrzedny = false
            };
            viewModel.KonfliktTytulu = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Tytul") ||
                CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "TytulyAlternatywne");
            viewModel.KonfliktOpisu = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Opis");
            viewModel.KonfliktOkladki = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Okladka");
            viewModel.KonfliktGatunkow = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Gatunki");
            viewModel.KonfliktPostaci = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Postacie");
            viewModel.KonfliktCech = CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "Cechy");
            viewModel.KonfliktZasobuNadrzednego = edycja.CzyProponujeZasobNadrzedny &&
                CzyKonfliktujePole(edycja.BazowyStanJson, viewModel.StanBiezacyJson, "ZasobNadrzednyId");
            viewModel.CzyStanBazowyNieznany = string.IsNullOrWhiteSpace(edycja.BazowyStanJson);
            ViewBag.PropozycjaNieaktualna = viewModel.KonfliktTytulu || viewModel.KonfliktOpisu || viewModel.KonfliktOkladki ||
                viewModel.KonfliktGatunkow || viewModel.KonfliktPostaci || viewModel.KonfliktCech || viewModel.KonfliktZasobuNadrzednego;

            return View(viewModel);
        }

        // POST: ZasobCyfrowy/Moderuj
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Moderuj(ModeracjaEdycjiViewModel model)
        {
            var edycja = await _context.EdycjeZasobow.FindAsync(model.EdycjaId);
            var zasob = await _context.ZasobyCyfrowe
                .Include(z => z.PostaciZasobu)
                .Include(z => z.GatunkiZasobu)
                .Include(z => z.CechyZasobu)
                .FirstOrDefaultAsync(z => z.Id == model.ZasobCyfrowyId);

            if (edycja == null || zasob == null || edycja.ZasobCyfrowyId != zasob.Id ||
                edycja.Status != StatusZasobu.Oczekujacy)
            {
                TempData["ErrorMessage"] = "Propozycja nie istnieje albo została już rozpatrzona.";
                return RedirectToAction(nameof(Index));
            }

            var aktualnyStan = SerializujStanZasobu(zasob);
            if (!string.Equals(model.StanBiezacyJson, aktualnyStan, StringComparison.Ordinal))
            {
                TempData["ErrorMessage"] = "Dane zasobu zmieniły się od otwarcia formularza. Odśwież porównanie i podejmij decyzję ponownie.";
                return RedirectToAction(nameof(Moderuj), new { id = edycja.Id });
            }

            if (!(model.ZastosujTytul || model.ZastosujOpis || model.ZastosujOkladke ||
                  model.ZastosujGatunki || model.ZastosujPostacie || model.ZastosujCechy || model.ZastosujZasobNadrzedny))
            {
                TempData["ErrorMessage"] = "Zaznacz przynajmniej jedną zmianę do zastosowania.";
                return RedirectToAction(nameof(Moderuj), new { id = edycja.Id });
            }

            using var transaction = await _context.Database.BeginTransactionAsync();
            var staraSciezkaOkladki = zasob.SciezkaOkladki;
            var stareIdOkladki = zasob.IdOkladkiZewnetrznej;
            string? nowyIdOkladki = null;
            bool transakcjaZatwierdzona = false;
            try
            {
                bool zastosowanoZmiane = false;

                if (model.ZastosujTytul)
                {
                    if (string.IsNullOrWhiteSpace(edycja.ProponowanyTytul))
                        throw new InvalidOperationException("Proponowany tytuł jest pusty.");
                    if (zasob.Tytul != edycja.ProponowanyTytul || zasob.TytulyAlternatywne != edycja.ProponowaneTytulyAlternatywne)
                    {
                        zasob.Tytul = edycja.ProponowanyTytul;
                        zasob.TytulyAlternatywne = edycja.ProponowaneTytulyAlternatywne;
                        zastosowanoZmiane = true;
                    }
                }

                if (model.ZastosujOpis && edycja.ProponowanyOpis != zasob.Opis)
                {
                    zasob.Opis = edycja.ProponowanyOpis;
                    zastosowanoZmiane = true;
                }

                if (model.ZastosujOkladke && !string.IsNullOrWhiteSpace(edycja.ProponowanaSciezkaOkladki) &&
                    edycja.ProponowanaSciezkaOkladki != zasob.SciezkaOkladki)
                {
                    if (edycja.ProponowanaSciezkaOkladki.StartsWith("oczekujace:zasoby/", StringComparison.Ordinal))
                    {
                        var opublikowanaOkladka = await _magazynZdjec.OpublikujOkladkeAsync(edycja.ProponowanaSciezkaOkladki);
                        zasob.SciezkaOkladki = opublikowanaOkladka.Sciezka;
                        zasob.IdOkladkiZewnetrznej = opublikowanaOkladka.PublicId;
                        nowyIdOkladki = opublikowanaOkladka.PublicId;
                    }
                    else
                    {
                        // Zachowuje obsługę starszych propozycji zapisanych jako URL lub Data URL.
                        zasob.SciezkaOkladki = edycja.ProponowanaSciezkaOkladki;
                        zasob.IdOkladkiZewnetrznej = null;
                    }
                    zastosowanoZmiane = true;
                }

                if (model.ZastosujGatunki && edycja.ProponowaneGatunkiIds != null)
                {
                    if (!SprobujParsowacId(edycja.ProponowaneGatunkiIds, out var noweGatunkiIds))
                        throw new InvalidOperationException("Lista proponowanych gatunków jest nieprawidłowa.");
                    var obecneIds = zasob.GatunkiZasobu.Select(g => g.GatunekId).OrderBy(x => x).ToArray();
                    if (!obecneIds.SequenceEqual(noweGatunkiIds.OrderBy(x => x)))
                    {
                        var dozwoloneGatunkiIds = await _context.Gatunki
                            .Where(g => g.KategoriaId == zasob.KategoriaId && noweGatunkiIds.Contains(g.Id))
                            .Select(g => g.Id).ToListAsync();
                        if (dozwoloneGatunkiIds.Count != noweGatunkiIds.Distinct().Count())
                            throw new InvalidOperationException("Propozycja zawiera nieprawidłowy gatunek zasobu.");

                        _context.RemoveRange(zasob.GatunkiZasobu);
                        foreach (var gatunekId in noweGatunkiIds)
                            zasob.GatunkiZasobu.Add(new GatunekZasobuCyfrowego { GatunekId = gatunekId });
                        zastosowanoZmiane = true;
                    }
                }

                if (model.ZastosujPostacie && edycja.ProponowanePostacieIds != null)
                {
                    if (!SprobujParsowacId(edycja.ProponowanePostacieIds, out var noweIds))
                        throw new InvalidOperationException("Lista proponowanych postaci jest nieprawidłowa.");
                    var zatwierdzoneIds = await _context.Postacie
                        .Where(p => noweIds.Contains(p.Id) && p.Status == StatusZasobu.Zatwierdzony)
                        .Select(p => p.Id).ToListAsync();
                    if (zatwierdzoneIds.Count != noweIds.Distinct().Count())
                        throw new InvalidOperationException("Propozycja zawiera postać, która nie istnieje lub nie jest zatwierdzona.");
                    var obecneIds = zasob.PostaciZasobu.Select(pz => pz.PostacId).OrderBy(x => x).ToArray();
                    if (!obecneIds.SequenceEqual(noweIds.OrderBy(x => x)))
                    {
                        var noweIdSet = noweIds.ToHashSet();
                        var doUsuniecia = zasob.PostaciZasobu
                            .Where(pz => !noweIdSet.Contains(pz.PostacId))
                            .ToList();
                        _context.RemoveRange(doUsuniecia);

                        var istniejaceIdSet = zasob.PostaciZasobu
                            .Where(pz => noweIdSet.Contains(pz.PostacId))
                            .Select(pz => pz.PostacId)
                            .ToHashSet();
                        foreach (var postacId in noweIds.Where(postacId => !istniejaceIdSet.Contains(postacId)))
                            zasob.PostaciZasobu.Add(new PostacZasobu
                            {
                                PostacId = postacId,
                                Rola = "Main (Główna)",
                                StatusPrzypisania = StatusZasobu.Zatwierdzony
                            });
                        zastosowanoZmiane = true;
                    }
                }

                if (model.ZastosujCechy && edycja.ProponowaneCechyJson != null)
                {
                    var noweCechy = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, string[]>>(edycja.ProponowaneCechyJson)
                        ?? new Dictionary<int, string[]>();
                    var poprawneCechyIds = await _context.CechyKategorii
                        .Where(c => c.KategoriaId == zasob.KategoriaId && noweCechy.Keys.Contains(c.Id))
                        .Select(c => c.Id).ToListAsync();
                    if (poprawneCechyIds.Count != noweCechy.Keys.Distinct().Count())
                        throw new InvalidOperationException("Propozycja zawiera nieprawidłową cechę zasobu.");

                    var obecneCechy = zasob.CechyZasobu.ToDictionary(c => c.CechaKategoriiId, c => c.Wartosc);
                    var proponowaneCechy = noweCechy
                        .Select(kvp => new
                        {
                            Id = kvp.Key,
                            Wartosc = string.Join(",", (kvp.Value ?? Array.Empty<string>())
                                .Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
                        })
                        .Where(c => c.Wartosc.Length > 0)
                        .ToDictionary(c => c.Id, c => c.Wartosc);
                    bool cechySieZmieniaja = obecneCechy.Count != proponowaneCechy.Count ||
                        obecneCechy.Any(kvp => !proponowaneCechy.TryGetValue(kvp.Key, out var value) || value != kvp.Value);
                    if (cechySieZmieniaja)
                    {
                        _context.RemoveRange(zasob.CechyZasobu);
                        foreach (var cecha in proponowaneCechy)
                        {
                            zasob.CechyZasobu.Add(new CechaKategoriiZasobuCyfrowego
                            {
                                CechaKategoriiId = cecha.Key,
                                Wartosc = cecha.Value
                            });
                        }
                        zastosowanoZmiane = true;
                    }
                }

                if (model.ZastosujZasobNadrzedny && edycja.CzyProponujeZasobNadrzedny &&
                    zasob.ZasobNadrzednyId != edycja.ProponowanyZasobNadrzednyId)
                {
                    if (edycja.ProponowanyZasobNadrzednyId.HasValue &&
                        !await CzyMoznaUstawicZasobNadrzedny(zasob.Id, edycja.ProponowanyZasobNadrzednyId.Value))
                        throw new InvalidOperationException("Proponowany zasób nadrzędny nie jest zatwierdzony lub tworzy pętlę.");
                    zasob.ZasobNadrzednyId = edycja.ProponowanyZasobNadrzednyId;
                    zastosowanoZmiane = true;
                }

                if (!zastosowanoZmiane)
                {
                    await transaction.RollbackAsync();
                    TempData["ErrorMessage"] = "Zaznaczone pola nie zawierają zmian do zastosowania.";
                    return RedirectToAction(nameof(Moderuj), new { id = edycja.Id });
                }

                edycja.Status = Inzynierka.Models.StatusZasobu.Zatwierdzony;

                _context.Update(zasob);
                _context.Update(edycja);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                transakcjaZatwierdzona = true;
                await BezpiecznieUsunOczekujacaOkladke(edycja.ProponowanaSciezkaOkladki);
                _indeksWyszukiwania.UniewaznijZasoby();
                _indeksWyszukiwania.UniewaznijPostacie();
                if (!string.IsNullOrWhiteSpace(stareIdOkladki) && stareIdOkladki != nowyIdOkladki)
                    await BezpiecznieUsunOpublikowanaOkladke(stareIdOkladki);
                TempData["SuccessMessage"] = "Wybrane zmiany zasobu zostały zastosowane.";

                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                if (!transakcjaZatwierdzona && !string.IsNullOrWhiteSpace(nowyIdOkladki))
                    await BezpiecznieUsunOpublikowanaOkladke(nowyIdOkladki);
                TempData["ErrorMessage"] = "Nie udało się zastosować propozycji: " + ex.Message;
                return RedirectToAction(nameof(Index));
            }
        }

        // POST: ZasobCyfrowy/Zatwierdz/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Zatwierdz(int? id)
        {
            if (id == null) return NotFound();

            var zasobCyfrowy = await _context.ZasobyCyfrowe.FindAsync(id);
            if (zasobCyfrowy == null) return NotFound();
            if (zasobCyfrowy.Status != StatusZasobu.Oczekujacy)
            {
                TempData["ErrorMessage"] = "Ten zasób został już rozpatrzony.";
                return RedirectToAction(nameof(Index));
            }

            string? oczekujacaOkladka = null;
            string? opublikowanaOkladkaId = null;
            if (zasobCyfrowy.SciezkaOkladki?.StartsWith("oczekujace:zasoby/", StringComparison.Ordinal) == true)
            {
                oczekujacaOkladka = zasobCyfrowy.SciezkaOkladki;
                var opublikowanaOkladka = await _magazynZdjec.OpublikujOkladkeAsync(oczekujacaOkladka);
                zasobCyfrowy.SciezkaOkladki = opublikowanaOkladka.Sciezka;
                zasobCyfrowy.IdOkladkiZewnetrznej = opublikowanaOkladka.PublicId;
                opublikowanaOkladkaId = opublikowanaOkladka.PublicId;
            }

            zasobCyfrowy.Status = Inzynierka.Models.StatusZasobu.Zatwierdzony;

            try
            {
                _context.Update(zasobCyfrowy);
                await _context.SaveChangesAsync();
            }
            catch
            {
                if (opublikowanaOkladkaId != null)
                    await BezpiecznieUsunOpublikowanaOkladke(opublikowanaOkladkaId);
                throw;
            }

            if (oczekujacaOkladka != null)
                await BezpiecznieUsunOczekujacaOkladke(oczekujacaOkladka);
            _indeksWyszukiwania.UniewaznijZasoby();
            _indeksWyszukiwania.UniewaznijPostacie();

            TempData["SuccessMessage"] = "Zasób został zatwierdzony.";
            return RedirectToAction(nameof(Index));
        }

        // POST: ZasobCyfrowy/OdrzucEdycje/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> OdrzucEdycje(int id)
        {
            var edycja = await _context.EdycjeZasobow.FindAsync(id);

            if (edycja == null)
            {
                TempData["ErrorMessage"] = "Nie znaleziono propozycji edycji zasobu.";
                return RedirectToAction(nameof(Index));
            }

            if (edycja.Status != StatusZasobu.Oczekujacy)
            {
                TempData["ErrorMessage"] = "Ta propozycja została już rozpatrzona i nie można jej ponownie odrzucić.";
                return RedirectToAction(nameof(Index));
            }

            var proponowanaOkladka = edycja.ProponowanaSciezkaOkladki;
            _context.EdycjeZasobow.Remove(edycja);
            await _context.SaveChangesAsync();
            await BezpiecznieUsunOczekujacaOkladke(proponowanaOkladka);
            TempData["SuccessMessage"] = "Odrzucono propozycję edycji zasobu.";
            return RedirectToAction(nameof(Index));
        }

        // POST: ZasobCyfrowy/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var zasobCyfrowy = await _context.ZasobyCyfrowe
                .Include(z => z.GatunkiZasobu)
                .Include(z => z.CechyZasobu)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (zasobCyfrowy != null)
            {
                var proponowaneOkladki = await _context.EdycjeZasobow
                    .Where(e => e.ZasobCyfrowyId == id && e.ProponowanaSciezkaOkladki != null)
                    .Select(e => e.ProponowanaSciezkaOkladki)
                    .ToListAsync();
                var biezacaSciezkaOkladki = zasobCyfrowy.SciezkaOkladki;
                var biezaceIdOkladki = zasobCyfrowy.IdOkladkiZewnetrznej;

                _context.GatunkiZasobow.RemoveRange(zasobCyfrowy.GatunkiZasobu);
                _context.CechyZasobow.RemoveRange(zasobCyfrowy.CechyZasobu);

                var zasobyPodrzedne = await _context.ZasobyCyfrowe
                    .Where(z => z.ZasobNadrzednyId == id)
                    .ToListAsync();

                foreach (var podrzedny in zasobyPodrzedne)
                {
                    podrzedny.ZasobNadrzednyId = null;
                }

                _context.ZasobyCyfrowe.Remove(zasobCyfrowy);
                await _context.SaveChangesAsync();
                if (biezacaSciezkaOkladki?.StartsWith("oczekujace:", StringComparison.Ordinal) == true)
                    await BezpiecznieUsunOczekujacaOkladke(biezacaSciezkaOkladki);
                else if (!string.IsNullOrWhiteSpace(biezaceIdOkladki))
                    await BezpiecznieUsunOpublikowanaOkladke(biezaceIdOkladki);
                foreach (var proponowanaOkladka in proponowaneOkladki)
                    await BezpiecznieUsunOczekujacaOkladke(proponowanaOkladka);
                _indeksWyszukiwania.UniewaznijZasoby();
                _indeksWyszukiwania.UniewaznijPostacie();
            }

            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize]
        public async Task<IActionResult> ZaktualizujBiblioteke(int zasobId, int wartoscOceny, int statusZasobu)
        {
            if (wartoscOceny < 0 || wartoscOceny > 10 || statusZasobu < 1 || statusZasobu > 5)
                return BadRequest();

            var zasobJestWidoczny = await _context.ZasobyCyfrowe
                .AnyAsync(z => z.Id == zasobId && z.Status == StatusZasobu.Zatwierdzony);
            if (!zasobJestWidoczny)
                return NotFound();

            var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
            if (userId == null) return Challenge();

            var wpis = await _context.Oceny
                .FirstOrDefaultAsync(o => o.ZasobCyfrowyId == zasobId && o.UzytkownikId == userId);

            if (wpis != null)
            {
                wpis.Wartosc = wartoscOceny;
                wpis.Status = statusZasobu;
                _context.Update(wpis);
            }
            else
            {
                var nowyWpis = new Ocena
                {
                    ZasobCyfrowyId = zasobId,
                    UzytkownikId = userId,
                    Wartosc = wartoscOceny,
                    Status = statusZasobu,
                    DataWystawienia = DateTime.UtcNow
                };
                _context.Oceny.Add(nowyWpis);
            }

            await _context.SaveChangesAsync();
            _indeksWyszukiwania.UniewaznijZasoby();

            var nowaSrednia = await _context.Oceny
                .Where(o => o.ZasobCyfrowyId == zasobId && o.Wartosc > 0)
                .AverageAsync(o => (double?)o.Wartosc);

            return Json(new { success = true, nowaSrednia = nowaSrednia.HasValue ? Math.Round(nowaSrednia.Value, 2).ToString("0.00") : "N/A" });
        }

        // --- METODA API DLA DYNAMICZNEGO FORMULARZA ---
        [HttpGet]
        public async Task<IActionResult> PobierzGatunkiICechy(int kategoriaId)
        {
            var kategoriaIstnieje = await _context.Kategorie
                .Where(k => k.KategoriaId == kategoriaId)
                .AnyAsync();
            if (!kategoriaIstnieje)
            {
                return NotFound();
            }

            var gatunki = await _context.Gatunki
                .Where(g => g.KategoriaId == kategoriaId)
                .Select(g => new { id = g.Id, nazwa = g.Nazwa })
                .ToListAsync();

            var cechy = await _context.CechyKategorii
                .Where(c => c.KategoriaId == kategoriaId)
                .Select(c => new { id = c.Id, nazwa = c.Nazwa, dozwoloneWartosci = c.DozwoloneWartosci })
                .ToListAsync();

            return Json(new { gatunki, cechy });
        }
        [HttpGet]
        public async Task<IActionResult> SearchSuggestions(string term, string? kategoria = null)
        {
            if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 2 || term.Length > 100)
            {
                return Json(new List<object>());
            }

            var termLower = term.Trim().ToLowerInvariant();
            var slowaFrazy = termLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var zasoby = await _indeksWyszukiwania.PobierzZasobyAsync();
            if (!string.IsNullOrWhiteSpace(kategoria))
            {
                zasoby = zasoby
                    .Where(z => string.Equals(z.Kategoria, kategoria.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            var najlepszeWyniki = zasoby
                .Select(z => new {
                    Zasob = z,
                    Wynik = ObliczTrafienie(z.Tytul.ToLowerInvariant(), termLower, slowaFrazy)
                })
                .OrderByDescending(x => x.Wynik) // Najpierw najlepsze trafienia i literówki
                .ThenByDescending(x => x.Zasob.LiczbaOcen) // Przy równym dopasowaniu wyżej są popularniejsze zasoby.
                .Take(5)
                .ToList();

            var najlepszeIds = najlepszeWyniki.Select(x => x.Zasob.Id).ToArray();
            var okladki = await _context.ZasobyCyfrowe
                .AsNoTracking()
                .Where(z => najlepszeIds.Contains(z.Id) && z.Status == StatusZasobu.Zatwierdzony)
                .Select(z => new { z.Id, z.SciezkaOkladki })
                .ToDictionaryAsync(z => z.Id, z => z.SciezkaOkladki);

            var wynikiZPunktacja = najlepszeWyniki
                .Select(x => new {
                    id = x.Zasob.Id,
                    tytul = x.Zasob.Tytul,
                    kategoria = x.Zasob.Kategoria,
                    okladka = okladki.GetValueOrDefault(x.Zasob.Id) ?? "/images/default_cover.png"
                })
                .ToList();

            return Json(wynikiZPunktacja);
        }

        // Wyszukuje zatwierdzone zasoby, które mogą zostać ustawione jako nadrzędne.
        [HttpGet]
        [Authorize]
        public async Task<IActionResult> SzukajZasobowNadrzednych(int zasobId, string q)
        {
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2 || q.Length > 100)
                return Json(Array.Empty<object>());

            var fraza = q.Trim().ToLowerInvariant();
            var slowaFrazy = fraza.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var kandydaci = (await _indeksWyszukiwania.PobierzZasobyAsync())
                .Where(z => z.Id != zasobId)
                .Select(z => new
                {
                    Zasob = z,
                    Wynik = ObliczTrafienie(z.Tytul.ToLowerInvariant(), fraza, slowaFrazy)
                })
                .OrderByDescending(x => x.Wynik)
                .ThenBy(x => x.Zasob.Tytul)
                .Take(20)
                .ToList();

            var dozwoloneIds = new HashSet<int>();
            foreach (var kandydat in kandydaci)
            {
                if (zasobId <= 0 || await CzyMoznaUstawicZasobNadrzedny(zasobId, kandydat.Zasob.Id))
                    dozwoloneIds.Add(kandydat.Zasob.Id);
                if (dozwoloneIds.Count == 10) break;
            }

            var ids = dozwoloneIds.ToArray();
            var okladki = await _context.ZasobyCyfrowe.AsNoTracking()
                .Where(z => ids.Contains(z.Id) && z.Status == StatusZasobu.Zatwierdzony)
                .Select(z => new { z.Id, z.SciezkaOkladki })
                .ToDictionaryAsync(z => z.Id, z => z.SciezkaOkladki);

            var wyniki = kandydaci
                .Where(x => ids.Contains(x.Zasob.Id))
                .Select(x => new
                {
                    id = x.Zasob.Id,
                    tytul = x.Zasob.Tytul,
                    kategoria = x.Zasob.Kategoria,
                    okladka = okladki.GetValueOrDefault(x.Zasob.Id) ?? "/images/default_cover.png"
                })
                .ToList();

            return Json(wyniki);
        }

        private int ObliczTrafienie(string tekst, string pelnaFraza, string[] slowaFrazy)
        {
            if (string.IsNullOrWhiteSpace(tekst)) return 0;

            int punkty = 0;

            // 1. Idealne trafienie całej frazy
            if (tekst.Contains(pelnaFraza))
            {
                punkty += 100;
                if (tekst.StartsWith(pelnaFraza)) punkty += 50;
                return punkty;
            }

            var slowaTekstu = tekst.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            // 2. Oceniamy każde wpisane słowo z osobna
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

                        // Prawdziwa literówka (Levenshtein)
                        if (st.Length >= 3 && sf.Length >= 3)
                        {
                            int dystans = ObliczDystans(st, sf);
                            int maxBledow = sf.Length >= 5 ? 2 : 1;

                            if (dystans <= maxBledow)
                            {
                                najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, 40);
                                znalezionoMocne = true;
                            }
                        }

                        if (!znalezionoMocne)
                        {
                            // Fragment słowa
                            if (st.Contains(sf) || sf.Contains(st))
                            {
                                najlepszyWynikSlowa = Math.Max(najlepszyWynikSlowa, 20);
                            }
                            else
                            {
                                // Punkty pocieszenia za wspólne znaki (żeby lista nigdy nie była pusta)
                                int wspolne = st.Intersect(sf).Count();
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

        // Metoda pomocnicza obliczająca fizyczny dystans literówek (Algorytm Levenshteina)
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


        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DodajKomentarz(int zasobCyfrowyId, string tresc, int? komentarzNadrzednyId)
        {
            if (string.IsNullOrWhiteSpace(tresc))
            {
                return RedirectToAction(nameof(Details), new { id = zasobCyfrowyId });
            }

            var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
            if (userId == null)
            {
                return Challenge();
            }

            if (komentarzNadrzednyId.HasValue)
            {
                var komentarzNadrzedny = await _context.Komentarze
                    .FirstOrDefaultAsync(k => k.Id == komentarzNadrzednyId.Value && k.ZasobCyfrowyId == zasobCyfrowyId);
                if (komentarzNadrzedny == null || komentarzNadrzedny.CzyUkryty)
                {
                    return RedirectToAction(nameof(Details), new { id = zasobCyfrowyId });
                }
            }

            var zasobJestPubliczny = await _context.ZasobyCyfrowe
                .AnyAsync(z => z.Id == zasobCyfrowyId && z.Status == StatusZasobu.Zatwierdzony);
            if (!zasobJestPubliczny)
                return NotFound();

            var komentarz = new Komentarz
            {
                ZasobCyfrowyId = zasobCyfrowyId,
                Tresc = tresc,
                UzytkownikId = userId!,
                DataDodania = DateTime.UtcNow,
                KomentarzNadrzednyId = komentarzNadrzednyId // Przypisanie ID rodzica
            };

            _context.Komentarze.Add(komentarz);
            await _context.SaveChangesAsync();

            return RedirectToAction(nameof(Details), new { id = zasobCyfrowyId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReagujNaKomentarz(int komentarzId, bool czyPozytywna)
        {
            if (!User.Identity!.IsAuthenticated)
                return Json(new { success = false, redirect = "/Identity/Account/Login" });

            var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
            var komentarz = await _context.Komentarze.FirstOrDefaultAsync(k => k.Id == komentarzId);
            if (komentarz == null || komentarz.CzyUkryty)
                return Json(new { success = false, message = "Nie można ocenić ukrytego komentarza." });

            var zasobJestPubliczny = await _context.ZasobyCyfrowe
                .AnyAsync(z => z.Id == komentarz.ZasobCyfrowyId && z.Status == StatusZasobu.Zatwierdzony);
            if (!zasobJestPubliczny)
                return Json(new { success = false, message = "Ten zasób nie jest publiczny." });

            var reakcja = await _context.ReakcjeKomentarzy
                .FirstOrDefaultAsync(r => r.KomentarzId == komentarzId && r.UzytkownikId == userId);

            if (reakcja != null)
            {
                if (reakcja.CzyPozytywna == czyPozytywna)
                    _context.ReakcjeKomentarzy.Remove(reakcja); // Drugie kliknięcie w to samo usuwa głos
                else
                    reakcja.CzyPozytywna = czyPozytywna; // Zmiana zdania (z like na dislike)
            }
            else
            {
                _context.ReakcjeKomentarzy.Add(new ReakcjaKomentarza
                {
                    KomentarzId = komentarzId,
                    UzytkownikId = userId!,
                    CzyPozytywna = czyPozytywna
                });
            }

            await _context.SaveChangesAsync();

            var likes = await _context.ReakcjeKomentarzy.CountAsync(r => r.KomentarzId == komentarzId && r.CzyPozytywna);
            var dislikes = await _context.ReakcjeKomentarzy.CountAsync(r => r.KomentarzId == komentarzId && !r.CzyPozytywna);

            return Json(new { success = true, likes, dislikes });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ZglosKomentarz(int komentarzId, string powod)
        {
            if (!User.Identity!.IsAuthenticated)
            {
                return Json(new { success = false, message = "Musisz być zalogowany." });
            }

            var userId = User.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);

            // 1. Sprawdzamy, czy użytkownik już czasem nie zgłosił tego samego komentarza
            var czyJuzZgloszono = await _context.ZgloszeniaNaduzycia
                .AnyAsync(z => z.KomentarzId == komentarzId && z.UzytkownikId == userId);

            if (czyJuzZgloszono)
            {
                return Json(new { success = false, message = "Już zgłosiłeś ten komentarz." });
            }

            // 2. Pobieramy komentarz, żeby dowiedzieć się, jakiej gry (ZasobCyfrowyId) dotyczy
            var komentarz = await _context.Komentarze.FindAsync(komentarzId);
            if (komentarz == null || komentarz.CzyUkryty)
            {
                return Json(new { success = false, message = "Komentarz nie istnieje lub został ukryty." });
            }

            var zasobJestPubliczny = await _context.ZasobyCyfrowe
                .AnyAsync(z => z.Id == komentarz.ZasobCyfrowyId && z.Status == StatusZasobu.Zatwierdzony);
            if (!zasobJestPubliczny)
                return Json(new { success = false, message = "Ten zasób nie jest publiczny." });

            // 3. Tworzymy i zapisujemy zgłoszenie
            var zgloszenie = new ZgloszenieNaduzycia
            {
                KomentarzId = komentarzId,
                ZasobCyfrowyId = komentarz.ZasobCyfrowyId, // Przypisujemy do konkretnej gry
                UzytkownikId = userId!,
                Powod = powod,
                CzyRozpatrzone = false
            };

            _context.ZgloszeniaNaduzycia.Add(zgloszenie);
            await _context.SaveChangesAsync();

            return Json(new { success = true });
        }
        private static bool SprobujParsowacId(string wartosc, out int[] ids)
        {
            if (string.IsNullOrWhiteSpace(wartosc))
            {
                ids = Array.Empty<int>();
                return true;
            }

            var elementy = wartosc.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!elementy.All(element => int.TryParse(element, out _)))
            {
                ids = Array.Empty<int>();
                return false;
            }

            ids = elementy.Select(int.Parse).Distinct().ToArray();
            return true;
        }

        private static string SerializujStanZasobu(ZasobCyfrowy zasob)
        {
            string? hashOkladki = zasob.SciezkaOkladki == null
                ? null
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(zasob.SciezkaOkladki)));

            var stan = new
            {
                zasob.Tytul,
                zasob.TytulyAlternatywne,
                zasob.Opis,
                zasob.ZasobNadrzednyId,
                Okladka = hashOkladki,
                Gatunki = zasob.GatunkiZasobu.Select(g => g.GatunekId).OrderBy(id => id).ToArray(),
                Postacie = zasob.PostaciZasobu
                    .Select(pz => new { pz.PostacId, pz.Rola, pz.StatusPrzypisania, pz.CzyOczekujeNaUsuniecie })
                    .OrderBy(pz => pz.PostacId).ThenBy(pz => pz.Rola).ToArray(),
                Cechy = zasob.CechyZasobu
                    .Select(c => new { c.CechaKategoriiId, c.Wartosc })
                    .OrderBy(c => c.CechaKategoriiId).ToArray()
            };

            return System.Text.Json.JsonSerializer.Serialize(stan);
        }

        private static bool CzyKonfliktujePole(string? stanBazowyJson, string aktualnyStanJson, string nazwaPola)
        {
            if (string.IsNullOrWhiteSpace(stanBazowyJson))
                return true;

            try
            {
                using var stanBazowy = System.Text.Json.JsonDocument.Parse(stanBazowyJson);
                using var stanAktualny = System.Text.Json.JsonDocument.Parse(aktualnyStanJson);
                if (!stanBazowy.RootElement.TryGetProperty(nazwaPola, out var wartoscBazowa) ||
                    !stanAktualny.RootElement.TryGetProperty(nazwaPola, out var wartoscAktualna))
                    return false;

                return !string.Equals(wartoscBazowa.GetRawText(), wartoscAktualna.GetRawText(), StringComparison.Ordinal);
            }
            catch (System.Text.Json.JsonException)
            {
                return true;
            }
        }

        private async Task UstawWybranyZasobNadrzedny(int? zasobNadrzednyId)
        {
            ViewBag.ZasobNadrzednyTytul = zasobNadrzednyId.HasValue
                ? await _context.ZasobyCyfrowe.AsNoTracking()
                    .Where(z => z.Id == zasobNadrzednyId.Value)
                    .Select(z => z.Tytul)
                    .FirstOrDefaultAsync()
                : null;
        }

        private async Task<string> ZapiszOczekujacaOkladke(IFormFile plik)
        {
            const long maksymalnyRozmiar = 5 * 1024 * 1024;
            if (plik.Length > maksymalnyRozmiar)
                throw new InvalidDataException("Okładka może mieć maksymalnie 5 MB.");

            await using var strumien = new MemoryStream();
            await plik.CopyToAsync(strumien);
            var dane = strumien.ToArray();
            var rozszerzenie = RozpoznajRozszerzenieObrazu(dane);
            if (rozszerzenie == null)
                throw new InvalidDataException("Wybierz prawidłowy plik PNG, JPEG, GIF, BMP lub WebP.");

            await using var daneDoWyslania = new MemoryStream(dane);
            return await _magazynZdjec.ZapiszOczekujacaOkladkeAsync(daneDoWyslania, plik.FileName, rozszerzenie);
        }

        private string? UtworzPodgladOkladki(string? zapis)
        {
            if (string.IsNullOrWhiteSpace(zapis)) return null;
            return zapis.StartsWith("oczekujace:", StringComparison.Ordinal)
                ? _magazynZdjec.UtworzPodglad(zapis) ?? "/images/default_cover.png"
                : zapis;
        }

        // Sprzątanie magazynu zewnętrznego nie może cofnąć ani zgłosić błędu po zapisaniu decyzji w bazie.
        private async Task BezpiecznieUsunOczekujacaOkladke(string? zapis)
        {
            try
            {
                await _magazynZdjec.UsunOczekujaceAsync(zapis);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Nie udało się usunąć oczekującej okładki {Zapis}.", zapis);
            }
        }

        private async Task BezpiecznieUsunOpublikowanaOkladke(string? publicId)
        {
            try
            {
                await _magazynZdjec.UsunOpublikowaneAsync(publicId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Nie udało się usunąć opublikowanej okładki {PublicId}.", publicId);
            }
        }

        private static string? RozpoznajRozszerzenieObrazu(byte[] dane)
        {
            if (dane.Length >= 8 && dane.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
            if (dane.Length >= 3 && dane[0] == 0xFF && dane[1] == 0xD8 && dane[2] == 0xFF) return ".jpg";
            if (dane.Length >= 6 && System.Text.Encoding.ASCII.GetString(dane, 0, 3) == "GIF") return ".gif";
            if (dane.Length >= 2 && dane[0] == (byte)'B' && dane[1] == (byte)'M') return ".bmp";
            if (dane.Length >= 12 && System.Text.Encoding.ASCII.GetString(dane, 0, 4) == "RIFF" &&
                System.Text.Encoding.ASCII.GetString(dane, 8, 4) == "WEBP") return ".webp";
            return null;
        }

        private List<SelectListItem> PobierzKategorieDoDodawania()
        {
            return _context.Kategorie
                .AsNoTracking()
                .ToList()
                .Where(k => KategorieAktywne.Contains(k.Nazwa))
                .Select(k => new SelectListItem
                {
                    Value = k.KategoriaId.ToString(),
                    Text = k.Nazwa
                })
                .ToList();
        }

        private async Task WalidujSzczegolyZasobu(
            ZasobCyfrowy zasob,
            int[]? wybraneGatunki,
            Dictionary<int, string[]>? wartosciCech,
            int? edytowanyZasobId = null)
        {
            var nazwaKategorii = await _context.Kategorie
                .Where(k => k.KategoriaId == zasob.KategoriaId)
                .Select(k => k.Nazwa)
                .FirstOrDefaultAsync();
            if (nazwaKategorii == null ||
                (!KategorieAktywne.Contains(nazwaKategorii) && !edytowanyZasobId.HasValue))
            {
                ModelState.AddModelError(nameof(zasob.KategoriaId), "Wybrana kategoria nie jest już dostępna do dodawania zasobów.");
                return;
            }

            var gatunkiIds = (wybraneGatunki ?? Array.Empty<int>()).Distinct().ToArray();
            var prawidloweGatunki = await _context.Gatunki
                .Where(g => g.KategoriaId == zasob.KategoriaId && gatunkiIds.Contains(g.Id))
                .Select(g => g.Id)
                .ToListAsync();
            if (prawidloweGatunki.Count != gatunkiIds.Length)
                ModelState.AddModelError(nameof(wybraneGatunki), "Jeden z wybranych gatunków nie należy do tej kategorii.");

            var cechy = wartosciCech ?? new Dictionary<int, string[]>();
            var cechyIds = cechy.Keys.Distinct().ToArray();
            var definicjeCech = await _context.CechyKategorii
                .Where(c => c.KategoriaId == zasob.KategoriaId && cechyIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Nazwa, c.DozwoloneWartosci })
                .ToListAsync();
            if (definicjeCech.Count != cechyIds.Length)
                ModelState.AddModelError(nameof(wartosciCech), "Jedna z wybranych cech nie należy do tej kategorii.");

            foreach (var definicja in definicjeCech.Where(c => !string.IsNullOrWhiteSpace(c.DozwoloneWartosci)))
            {
                var dozwolone = definicja.DozwoloneWartosci!
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var przeslane = cechy[definicja.Id] ?? Array.Empty<string>();
                if (przeslane.Where(v => !string.IsNullOrWhiteSpace(v))
                    .Any(v => !dozwolone.Contains(v.Trim(), StringComparer.OrdinalIgnoreCase)))
                {
                    ModelState.AddModelError(nameof(wartosciCech), $"Cecha „{definicja.Nazwa}” zawiera niedozwoloną wartość.");
                }
            }

            if (!await CzyTerminPremieryJestPoprawny(zasob.KategoriaId, cechy))
                ModelState.AddModelError(nameof(wartosciCech), "Wybierz poprawny rok, miesiąc i dzień premiery.");

            int? poprzedniZasobNadrzednyId = edytowanyZasobId.HasValue
                ? await _context.ZasobyCyfrowe.Where(z => z.Id == edytowanyZasobId.Value)
                    .Select(z => z.ZasobNadrzednyId).FirstOrDefaultAsync()
                : null;
            bool zmienionoZasobNadrzedny = !edytowanyZasobId.HasValue || poprzedniZasobNadrzednyId != zasob.ZasobNadrzednyId;
            if (zmienionoZasobNadrzedny && zasob.ZasobNadrzednyId.HasValue &&
                !await CzyMoznaUstawicZasobNadrzedny(edytowanyZasobId ?? 0, zasob.ZasobNadrzednyId.Value))
            {
                ModelState.AddModelError(nameof(zasob.ZasobNadrzednyId), "Zasób nadrzędny musi być zatwierdzony i nie może tworzyć pętli w hierarchii.");
            }
        }

        private async Task<bool> CzyMoznaUstawicZasobNadrzedny(int zasobId, int zasobNadrzednyId)
        {
            var zasobNadrzedny = await _context.ZasobyCyfrowe
                .Where(z => z.Id == zasobNadrzednyId && z.Status == StatusZasobu.Zatwierdzony)
                .Select(z => new { z.Id, z.ZasobNadrzednyId })
                .FirstOrDefaultAsync();
            if (zasobNadrzedny == null || zasobNadrzedny.Id == zasobId)
                return false;

            var odwiedzone = new HashSet<int>();
            int? aktualnyId = zasobNadrzedny.Id;
            while (aktualnyId.HasValue && odwiedzone.Add(aktualnyId.Value))
            {
                if (aktualnyId.Value == zasobId)
                    return false;

                aktualnyId = await _context.ZasobyCyfrowe
                    .Where(z => z.Id == aktualnyId.Value)
                    .Select(z => z.ZasobNadrzednyId)
                    .FirstOrDefaultAsync();
            }

            return true;
        }

        [HttpGet]
        public async Task<IActionResult> PobierzOdpowiedzi(int komentarzId, int? pominId = null)
        {
            var komentarz = await _context.Komentarze
                .Where(k => k.Id == komentarzId)
                .Select(k => new { k.Id, k.ZasobCyfrowyId, k.CzyUkryty })
                .FirstOrDefaultAsync();
            if (komentarz == null || komentarz.CzyUkryty ||
                !await _context.ZasobyCyfrowe.AnyAsync(z => z.Id == komentarz.ZasobCyfrowyId && z.Status == StatusZasobu.Zatwierdzony))
                return NotFound();

            var odpowiedzi = await _context.Komentarze
                .Where(k => k.ZasobCyfrowyId == komentarz.ZasobCyfrowyId &&
                    k.KomentarzNadrzednyId == komentarzId && !k.CzyUkryty &&
                    (!pominId.HasValue || k.Id != pominId.Value))
                .OrderByDescending(k => k.Reakcje.Count(r => r.CzyPozytywna))
                .ThenByDescending(k => k.DataDodania)
                .Select(k => new
                {
                    id = k.Id,
                    tresc = k.Tresc,
                    k.UzytkownikId,
                    nick = k.Uzytkownik.Pseudonim ?? k.Uzytkownik.UserName,
                    awatar = k.Uzytkownik.SciezkaAwatara,
                    dataDodania = k.DataDodania,
                    likes = k.Reakcje.Count(r => r.CzyPozytywna),
                    dislikes = k.Reakcje.Count(r => !r.CzyPozytywna),
                    liczbaOdpowiedzi = _context.Komentarze.Count(odpowiedz =>
                        odpowiedz.KomentarzNadrzednyId == k.Id && !odpowiedz.CzyUkryty)
                })
                .ToListAsync();

            return Json(odpowiedzi);
        }

        private async Task<bool> CzyTerminPremieryJestPoprawny(
            int kategoriaId,
            Dictionary<int, string[]>? wartosciCech)
        {
            if (wartosciCech == null || wartosciCech.Count == 0)
            {
                return true;
            }

            var idCechyDaty = await _context.CechyKategorii
                .Where(c => c.KategoriaId == kategoriaId && c.Nazwa == "Data premiery")
                .Select(c => c.Id)
                .FirstOrDefaultAsync();
            if (idCechyDaty == 0 || !wartosciCech.TryGetValue(idCechyDaty, out var terminy))
            {
                return true;
            }

            return terminy.All(termin =>
                termin == "TBA" ||
                (!string.IsNullOrWhiteSpace(termin) && termin.Length == 4 && int.TryParse(termin, out var rok) && rok > 0) ||
                !string.IsNullOrWhiteSpace(termin) &&
                DateTime.TryParseExact(
                    termin,
                    new[] { "yyyy-MM", "yyyy-MM-dd" },
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out _));
        }
    }
}

using Inzynierka.Data;
using Inzynierka.Models;
using Inzynierka.ViewModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace Inzynierka.Controllers
{
    // Przygotowuje rankingi, zestawienia sezonowe oraz wyniki wyszukiwania zasobów.
    public class KatalogController : Controller
    {
        private static readonly HashSet<string> KategoriePubliczne = new(StringComparer.OrdinalIgnoreCase)
        {
            "GRA", "FILM", "SERIAL", "KSIAZKA", "MUZYKA"
        };

        // Wyświetla wspólne wyniki wyszukiwania z wszystkich publicznych kategorii.
        [HttpGet]
        public async Task<IActionResult> Global(string szukanaFraza)
        {
            var fraza = szukanaFraza?.Trim();
            ViewBag.SzukanaFraza = fraza;

            var wyniki = new List<ZasobRankingViewModel>();
            if (!string.IsNullOrWhiteSpace(fraza))
            {
                var zasoby = await _context.ZasobyCyfrowe
                    .AsNoTracking()
                    .Include(z => z.Kategoria)
                    .Include(z => z.GatunkiZasobu).ThenInclude(gz => gz.Gatunek)
                    .Include(z => z.CechyZasobu).ThenInclude(cz => cz.CechaKategorii)
                    .Include(z => z.Oceny)
                    .Where(z => z.Status == StatusZasobu.Zatwierdzony &&
                        (z.Tytul.Contains(fraza) ||
                         (z.TytulyAlternatywne != null && z.TytulyAlternatywne.Contains(fraza)) ||
                         z.SlowaKluczowe.Any(sk => sk.Slowo.Contains(fraza))))
                    .OrderBy(z => z.Tytul)
                    .Take(100)
                    .ToListAsync();

                wyniki = zasoby.Select(z => new ZasobRankingViewModel
                {
                    Zasob = z,
                    SredniaOcena = z.Oceny.Where(o => o.Wartosc > 0).Average(o => (double?)o.Wartosc) ?? 0,
                    LiczbaGlosow = z.Oceny.Count(o => o.Wartosc > 0)
                }).ToList();
            }

            return View(wyniki);
        }

        private readonly ApplicationDbContext _context;

        public KatalogController(ApplicationDbContext context)
        {
            _context = context;
        }

        // Wyświetla najwyżej oceniane zasoby z wybranej kategorii.
        public async Task<IActionResult> Top(string kategoria, int page = 1)
        {
            if (string.IsNullOrEmpty(kategoria) || !KategoriePubliczne.Contains(kategoria))
            {
                return RedirectToAction("Index", "Home");
            }

            ViewBag.Kategoria = kategoria.ToUpper();

            const int pageSize = 50;
            page = Math.Max(1, page);
            var rankingQuery = _context.ZasobyCyfrowe
                .Include(z => z.Kategoria)
                .Where(z => z.Kategoria.Nazwa.ToUpper() == kategoria.ToUpper() &&
                            z.Status == StatusZasobu.Zatwierdzony)
                .Select(z => new ZasobRankingViewModel
                {
                    Zasob = z,
                    SredniaOcena = _context.Oceny
                        .Where(o => o.ZasobCyfrowyId == z.Id && o.Wartosc > 0)
                        .Average(o => (double?)o.Wartosc) ?? 0.0,
                    LiczbaGlosow = _context.Oceny
                        .Count(o => o.ZasobCyfrowyId == z.Id && o.Wartosc > 0)
                })
                // Zasoby bez ocen nie trafiają do rankingu; przy remisie decyduje liczba głosów.
                .Where(z => z.LiczbaGlosow > 0)
                .OrderByDescending(z => z.SredniaOcena)
                .ThenByDescending(z => z.LiczbaGlosow);

            var totalItems = await rankingQuery.CountAsync();
            var totalPages = Math.Max(1, (int)Math.Ceiling(totalItems / (double)pageSize));
            page = Math.Min(page, totalPages);
            ViewBag.Page = page;
            ViewBag.TotalPages = totalPages;
            var topZasoby = await rankingQuery
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            if (User.Identity?.IsAuthenticated == true)
            {
                var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

                // Oceny użytkownika są przekazywane widokowi w jednym słowniku dla całej listy.
                var mojeOceny = await _context.Oceny
                    .Where(o => o.UzytkownikId == userId)
                    .GroupBy(o => o.ZasobCyfrowyId)
                    .ToDictionaryAsync(g => g.Key, g => g.FirstOrDefault());

                ViewBag.MojeOceny = mojeOceny;
            }

            return View(topZasoby);
        }

        // Pokazuje zatwierdzone zasoby, których premiera przypada na wybrany sezon.
        public async Task<IActionResult> Sezonowe(
            string kategoria,
            string? sezon,
            string? rok,
            string? poraRoku)
        {
            if (string.IsNullOrWhiteSpace(kategoria) || !KategoriePubliczne.Contains(kategoria))
            {
                return RedirectToAction("Index", "Home");
            }

            var kat = await _context.Kategorie
                .FirstOrDefaultAsync(k => k.Nazwa.ToUpper() == kategoria.ToUpper());
            if (kat == null || !KategoriePubliczne.Contains(kat.Nazwa))
            {
                return NotFound();
            }

            var dzisiaj = DateTime.Today;
            var maksymalnyRok = dzisiaj.Year + 5;
            var nazwyPorRoku = new[] { "Zima", "Wiosna", "Lato", "Jesień" };
            var maksymalnyIndeksSezonu = maksymalnyRok * 4 + 3;
            var zapisaneDaty = await _context.CechyZasobow
                .Where(cz => cz.CechaKategorii.Nazwa == "Data premiery" &&
                    cz.ZasobCyfrowy.KategoriaId == kat.KategoriaId &&
                    cz.ZasobCyfrowy.Status == StatusZasobu.Zatwierdzony)
                .Select(cz => cz.Wartosc)
                .Distinct()
                .ToListAsync();

            // Dolna granica wynika z najwcześniejszej zatwierdzonej daty premiery.
            var najwczesniejszyIndeksSezonu = zapisaneDaty
                .Select(PobierzIndeksSezonu)
                .Where(indeks => indeks.HasValue)
                .Select(indeks => indeks!.Value)
                .DefaultIfEmpty(dzisiaj.Year * 4)
                .Min();
            najwczesniejszyIndeksSezonu = Math.Min(najwczesniejszyIndeksSezonu, maksymalnyIndeksSezonu);
            var pierwszyRok = najwczesniejszyIndeksSezonu / 4;

            var nazwaDomyslnegoSezonu = dzisiaj.Month switch
            {
                12 or 1 or 2 => "Zima",
                >= 3 and <= 5 => "Wiosna",
                >= 6 and <= 8 => "Lato",
                _ => "Jesień"
            };
            var rokDomyslnegoSezonu = dzisiaj.Month == 12 ? dzisiaj.Year + 1 : dzisiaj.Year;
            var czyPozniej = string.Equals(sezon?.Trim(), "Później", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(poraRoku))
            {
                if (!nazwyPorRoku.Contains(poraRoku) || !int.TryParse(rok, out var wybranyRok))
                {
                    return BadRequest();
                }

                sezon = $"{poraRoku} {Math.Clamp(wybranyRok, pierwszyRok, maksymalnyRok)}";
                czyPozniej = false;
            }
            else if (string.IsNullOrWhiteSpace(sezon) && int.TryParse(rok, out var rokZeStaregoLinku))
            {
                sezon = $"{nazwaDomyslnegoSezonu} {Math.Clamp(rokZeStaregoLinku, pierwszyRok, maksymalnyRok)}";
            }
            else if (string.IsNullOrWhiteSpace(sezon))
            {
                sezon = $"{nazwaDomyslnegoSezonu} {rokDomyslnegoSezonu}";
            }

            sezon = sezon!.Trim();
            var sezonDoNawigacji = czyPozniej
                ? $"{nazwaDomyslnegoSezonu} {rokDomyslnegoSezonu}"
                : sezon;
            var czesciSezonu = sezonDoNawigacji.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (czesciSezonu.Length != 2 || !nazwyPorRoku.Contains(czesciSezonu[0]) ||
                !int.TryParse(czesciSezonu[1], out var rokSezonu))
            {
                return BadRequest();
            }

            // Ogranicza sezon również wtedy, gdy użytkownik ręcznie zmieni parametr adresu URL.
            var indeksWybranegoSezonu = rokSezonu * 4 + Array.IndexOf(nazwyPorRoku, czesciSezonu[0]);
            indeksWybranegoSezonu = Math.Clamp(indeksWybranegoSezonu, najwczesniejszyIndeksSezonu, maksymalnyIndeksSezonu);
            rokSezonu = indeksWybranegoSezonu / 4;
            var nazwaSezonu = nazwyPorRoku[indeksWybranegoSezonu % 4];
            sezonDoNawigacji = $"{nazwaSezonu} {rokSezonu}";

            var miesiace = nazwaSezonu switch
            {
                "Zima" => new[] { $"{rokSezonu - 1}-12", $"{rokSezonu}-01", $"{rokSezonu}-02" },
                "Wiosna" => new[] { $"{rokSezonu}-03", $"{rokSezonu}-04", $"{rokSezonu}-05" },
                "Lato" => new[] { $"{rokSezonu}-06", $"{rokSezonu}-07", $"{rokSezonu}-08" },
                _ => new[] { $"{rokSezonu}-09", $"{rokSezonu}-10", $"{rokSezonu}-11" }
            };

            // Nawigacja pokazuje tylko sezony od najstarszej premiery do limitu pięciu lat.
            var wszystkieSezony = Enumerable
                .Range(najwczesniejszyIndeksSezonu, maksymalnyIndeksSezonu - najwczesniejszyIndeksSezonu + 1)
                .Select(indeks => $"{nazwyPorRoku[indeks % 4]} {indeks / 4}")
                .ToList();
            var indeksSezonu = wszystkieSezony.IndexOf(sezonDoNawigacji);
            var poczatekZakladek = Math.Clamp(indeksSezonu - 1, 0, Math.Max(0, wszystkieSezony.Count - 4));
            var dostepneZakladki = wszystkieSezony.Skip(poczatekZakladek).Take(4).ToList();
            if (!dostepneZakladki.Contains("Później"))
            {
                dostepneZakladki.Add("Później");
            }

            var nazwaCechyTworcow = kat.Nazwa.ToUpper() switch
            {
                "GRA" => "Deweloper",
                "FILM" => "Reżyser",
                "KSIAZKA" => "Autor",
                "MUZYKA" => "Wykonawca",
                _ => "Twórca"
            };

            var query = _context.ZasobyCyfrowe
                .Include(z => z.GatunkiZasobu).ThenInclude(gz => gz.Gatunek)
                .Include(z => z.CechyZasobu).ThenInclude(cz => cz.CechaKategorii)
                .Include(z => z.Oceny)
                .Where(z => z.KategoriaId == kat.KategoriaId && z.Status == StatusZasobu.Zatwierdzony);

            if (czyPozniej)
            {
                var pierwszyRokPoZakresie = (maksymalnyRok + 1).ToString();
                query = query.Where(z => z.CechyZasobu.Any(cz =>
                    cz.CechaKategorii.Nazwa == "Data premiery" &&
                    (cz.Wartosc == "TBA" || cz.Wartosc.Length == 4 ||
                     cz.Wartosc.CompareTo(pierwszyRokPoZakresie) >= 0)));
            }
            else
            {
                query = query.Where(z => z.CechyZasobu.Any(cz =>
                    cz.CechaKategorii.Nazwa == "Data premiery" &&
                    (cz.Wartosc.StartsWith(miesiace[0]) || cz.Wartosc.StartsWith(miesiace[1]) || cz.Wartosc.StartsWith(miesiace[2]))));
            }

            var pobraneZasoby = await query
                .OrderByDescending(z => z.Oceny.Count(o => o.Wartosc > 0))
                .ToListAsync();
            var viewModel = new SezonoweViewModel
            {
                Kategoria = kat.Nazwa.ToUpper(),
                AktualnySezon = czyPozniej ? "Później" : sezonDoNawigacji,
                NawigacjaSezonow = dostepneZakladki,
                NajwczesniejszyRok = pierwszyRok,
                NazwaCechyTworcow = nazwaCechyTworcow,
                Wyniki = pobraneZasoby.Select(z => new ZasobRankingViewModel
                {
                    Zasob = z,
                    SredniaOcena = z.Oceny.Where(o => o.Wartosc > 0).Average(o => (double?)o.Wartosc) ?? 0.0,
                    LiczbaGlosow = z.Oceny.Count(o => o.Wartosc > 0)
                }).ToList()
            };

            return View(viewModel);
        }

        // Zamienia datę premiery albo starszy zapis sezonu na indeks chronologiczny.
        private static int? PobierzIndeksSezonu(string wartosc)
        {
            if (wartosc == "TBA")
            {
                return null;
            }

            var czesci = wartosc.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (wartosc.Length >= 4 && int.TryParse(wartosc[..4], out var rokDaty))
            {
                var miesiac = wartosc.Length >= 7 && int.TryParse(wartosc.Substring(5, 2), out var zapisanyMiesiac)
                    ? zapisanyMiesiac
                    : 1;
                var indeksPory = miesiac switch
                {
                    1 or 2 or 12 => 0,
                    >= 3 and <= 5 => 1,
                    >= 6 and <= 8 => 2,
                    >= 9 and <= 11 => 3,
                    _ => -1
                };
                if (indeksPory >= 0)
                {
                    if (miesiac == 12) rokDaty++;
                    return rokDaty * 4 + indeksPory;
                }
            }


            return null;
        }
        // Przygotowuje filtry albo zwraca wyniki wyszukiwania w wybranej kategorii.
        public async Task<IActionResult> Szukaj(
            string kategoria,
            string szukanaFraza,
            List<int> wybraneGatunki,
            string wybranaCechaNazwa,
            string wybranaCechaWartosc,
            string sortowanie)
        {
            if (string.IsNullOrEmpty(kategoria) || !KategoriePubliczne.Contains(kategoria))
            {
                return RedirectToAction("Index", "Home");
            }

            var kat = await _context.Kategorie
                .FirstOrDefaultAsync(k =>
                    k.Nazwa.ToUpper() == kategoria.ToUpper());

            if (kat == null || !KategoriePubliczne.Contains(kat.Nazwa))
            {
                return NotFound();
            }

            var czyWyszukiwano =
                !string.IsNullOrWhiteSpace(szukanaFraza) ||
                (wybraneGatunki != null && wybraneGatunki.Any()) ||
                (!string.IsNullOrWhiteSpace(wybranaCechaNazwa) &&
                 !string.IsNullOrWhiteSpace(wybranaCechaWartosc)) ||
                !string.IsNullOrWhiteSpace(sortowanie);

            ViewBag.AktualneSortowanie = sortowanie;

            var nazwaCechyTworcow = kategoria.ToUpper() switch
            {
                "GRA" => "Deweloper",
                "FILM" => "Reżyser",
                "KSIAZKA" => "Autor",
                "MUZYKA" => "Wykonawca",
                _ => "Twórca"
            };

            var viewModel = new WyszukiwarkaViewModel
            {
                Kategoria = kategoria.ToUpper(),
                SzukanaFraza = szukanaFraza,
                WybraneGatunki = wybraneGatunki ?? new List<int>(),
                WybranaCechaNazwa = wybranaCechaNazwa,
                WybranaCechaWartosc = wybranaCechaWartosc,
                NazwaCechyTworcow = nazwaCechyTworcow,
                DostepneGatunki = await _context.Gatunki
                    .Where(g => g.KategoriaId == kat.KategoriaId)
                    .OrderBy(g => g.Nazwa)
                    .ToListAsync(),
                CzyWyszukiwano = czyWyszukiwano
            };

            if (!czyWyszukiwano)
            {
                // Bez aktywnych filtrów widok podpowiada najczęściej używane wartości cech.
                var cechyDlaKategorii = await _context.CechyKategorii
                    .Where(c => c.KategoriaId == kat.KategoriaId)
                    .ToListAsync();

                foreach (var cecha in cechyDlaKategorii)
                {
                    var suroweWartosci = await _context.CechyZasobow
                        .Where(cz =>
                            cz.CechaKategoriiId == cecha.Id &&
                            !string.IsNullOrWhiteSpace(cz.Wartosc))
                        .Select(cz => cz.Wartosc)
                        .ToListAsync();

                    var najczestszeWartosci = suroweWartosci
                        .SelectMany(w =>
                            w.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        .Select(w => w.Trim())
                        .GroupBy(w => w)
                        .OrderByDescending(g => g.Count())
                        .Select(g => g.Key)
                        .Take(20)
                        .ToList();

                    if (najczestszeWartosci.Any())
                    {
                        viewModel.DostepneCechy.Add(
                            cecha.Nazwa,
                            najczestszeWartosci);
                    }
                }
            }
            else
            {
                // Każdy podany filtr zawęża listę zatwierdzonych zasobów.
                var query = _context.ZasobyCyfrowe
                    .Include(z => z.GatunkiZasobu)
                        .ThenInclude(gz => gz.Gatunek)
                    .Include(z => z.CechyZasobu)
                        .ThenInclude(cz => cz.CechaKategorii)
                    .Include(z => z.Oceny)
                    .Where(z =>
                        z.KategoriaId == kat.KategoriaId &&
                        z.Status == StatusZasobu.Zatwierdzony)
                    .AsQueryable();

                if (!string.IsNullOrWhiteSpace(szukanaFraza))
                {
                    query = query.Where(z =>
                        z.Tytul.Contains(szukanaFraza) ||
                        (z.TytulyAlternatywne != null &&
                         z.TytulyAlternatywne.Contains(szukanaFraza)) ||
                        z.SlowaKluczowe.Any(sk => sk.Slowo.Contains(szukanaFraza)));
                }

                if (wybraneGatunki != null && wybraneGatunki.Any())
                {
                    query = query.Where(z =>
                        z.GatunkiZasobu.Any(gz =>
                            wybraneGatunki.Contains(gz.GatunekId)));
                }

                if (!string.IsNullOrWhiteSpace(wybranaCechaNazwa) &&
                    !string.IsNullOrWhiteSpace(wybranaCechaWartosc))
                {
                    query = query.Where(z =>
                        z.CechyZasobu.Any(cz =>
                            cz.CechaKategorii.Nazwa == wybranaCechaNazwa &&
                            cz.Wartosc.Contains(wybranaCechaWartosc)));
                }

                switch (sortowanie)
                {
                    case "srednia":
                        query = query.OrderByDescending(z =>
                            z.Oceny.Where(o => o.Wartosc > 0).Any()
                                ? z.Oceny
                                    .Where(o => o.Wartosc > 0)
                                    .Average(o => (double?)o.Wartosc)
                                : 0);
                        break;

                    case "popularnosc":
                        query = query.OrderByDescending(z =>
                            z.Oceny.Count(o => o.Wartosc > 0));
                        break;

                    case "data_premiery":
                        query = query.OrderByDescending(z => z.Id);
                        break;

                    default:
                        query = query.OrderBy(z => z.Tytul);
                        break;
                }

                var pobraneZasoby = await query
                    .Take(100)
                    .ToListAsync();

                viewModel.Wyniki = pobraneZasoby
                    .Select(z => new ZasobRankingViewModel
                    {
                        Zasob = z,
                        SredniaOcena = z.Oceny
                            .Where(o => o.Wartosc > 0)
                            .Average(o => (double?)o.Wartosc) ?? 0.0,
                        LiczbaGlosow = z.Oceny.Count(o => o.Wartosc > 0)
                    })
                    .ToList();
            }

            return View(viewModel);
        }
    }
}

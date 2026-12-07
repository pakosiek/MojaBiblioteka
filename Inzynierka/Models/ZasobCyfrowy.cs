using System.ComponentModel.DataAnnotations;

namespace Inzynierka.Models
{
    // Reprezentuje stan weryfikacji zasobu w systemie moderacji
    public enum StatusZasobu
    {
        Oczekujacy, // Zasób wprowadzony przez użytkownika, oczekujący na decyzję administratora.
        Zatwierdzony, // Zasób zweryfikowany pozytywnie, widoczny w publicznym katalogu.
        Odrzucony // Zasób odrzucony, np. ze względu na błędne dane lub naruszenie regulaminu.
    }

    // Główna encja biznesowa reprezentująca zasób cyfrowy (np. grę, serial) w katalogu.
    public class ZasobCyfrowy
    {
        public int Id { get; set; }

        [Required(ErrorMessage = "Tytuł jest wymagany.")]
        public string Tytul { get; set; } = null!;
        public string? TytulyAlternatywne { get; set; }
        public string? Opis { get; set; }

        [Display(Name = "Okładka")]
        public string? SciezkaOkladki { get; set; }
        public string? IdOkladkiZewnetrznej { get; set; }

        // Status moderacji zasobu. Domyślnie nowo dodany zasób wymaga weryfikacji.
        public StatusZasobu Status { get; set; } = StatusZasobu.Oczekujacy;

        // Klucze obce
        [Display(Name = "Kategoria")]
        public int KategoriaId { get; set; }
        public Kategoria Kategoria { get; set; } = null!;

        // Identyfikator użytkownika, który pierwotnie utworzył ten zasób w systemie.
        public string UzytkownikId { get; set; } = null!;
        public ApplicationUser Uzytkownik { get; set; } = null!;

        // Opcjonalny identyfikator zasobu nadrzędnego.
        // Umożliwia budowanie hierarchii, np. przypisanie dodatku DLC bezpośrednio do gry bazowej.
        public int? ZasobNadrzednyId { get; set; }
        public ZasobCyfrowy? ZasobNadrzedny { get; set; }

        // Kolekcje powiązanych danych.
        public ICollection<Ocena> Oceny { get; set; } = new List<Ocena>();
        public ICollection<Komentarz> Komentarze { get; set; } = new List<Komentarz>();
        public ICollection<Link> Linki { get; set; } = new List<Link>();
        public ICollection<SlowoKluczowe> SlowaKluczowe { get; set; } = new List<SlowoKluczowe>();
        public ICollection<ZgloszenieNaduzycia> ZgloszeniaNaduzycia { get; set; } = new List<ZgloszenieNaduzycia>();
        public ICollection<GatunekZasobuCyfrowego> GatunkiZasobu { get; set; } = new List<GatunekZasobuCyfrowego>();
        public ICollection<CechaKategoriiZasobuCyfrowego> CechyZasobu { get; set; } = new List<CechaKategoriiZasobuCyfrowego>();
        public virtual ICollection<PostacZasobu> PostaciZasobu { get; set; } = new List<PostacZasobu>();
    }
}

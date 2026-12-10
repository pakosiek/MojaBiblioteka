using System.ComponentModel.DataAnnotations;

namespace Inzynierka.Models
{
    public class Ocena
    {
        public int Id { get; set; }

        // Wymuszenie skali ocen
        [Range(0, 10)]
        public int Wartosc { get; set; }
        public DateTime DataWystawienia { get; set; }
        // Identyfikator statusu postępu użytkownika (1 = W trakcie, 2 = Ukończone, 3 = Wstrzymane, 4 = Porzucone 5 = Planowane).
        public int Status { get; set; }

        // Relacja z ocenianym zasobem cyfrowym
        public int ZasobCyfrowyId { get; set; }
        public ZasobCyfrowy ZasobCyfrowy { get; set; } = null!;

        // Relacja z autorem oceny
        public string UzytkownikId { get; set; } = null!;
        public ApplicationUser Uzytkownik { get; set; } = null!;

        // Opcjonalne powiązanie oceny z recenzją tekstową
        public int? KomentarzId { get; set; }
        public Komentarz? Komentarz { get; set; }
    }
}

<p align="center">
  <img src="Inzynierka/wwwroot/images/logo.webp" alt="MojaBiblioteka logo" width="260">
</p>

<h1 align="center">MojaBiblioteka</h1>

<p align="center">
  A web application for discovering, rating and discussing digital media.
</p>

<p align="center">
  <a href="https://mojabiblioteka.onrender.com">Live demo</a>
  · .NET 10 · ASP.NET Core · PostgreSQL
</p>

> The application interface is currently available in Polish.

## About the project

MojaBiblioteka is a multi-category catalog for games, films, TV series, books and music. Users can discover titles, rate them, keep a personal list and discuss the media they enjoy.

The project was developed as an engineering thesis. It combines catalog management with user activity, character relationships and a moderation workflow for community-submitted content.

## Features

- Browse games, films, TV series, books and music.
- Search the catalog and filter titles by genre and selected attributes.
- Get search suggestions that account for misspellings.
- Explore rankings and seasonal releases.
- Rate titles and track their status in a personal library.
- Take part in threaded discussions and report inappropriate comments.
- Browse characters connected to titles and favorite a character's appearance in a specific title.
- View profile statistics and recent activity.
- Submit new titles, characters and edit suggestions for administrator review.
- Moderate submissions, proposed edits, character relationships and user reports.

## Technology

- **Backend:** C#, .NET 10, ASP.NET Core MVC, Razor Pages
- **Data access:** Entity Framework Core
- **Database:** PostgreSQL hosted on Neon
- **Accounts and roles:** ASP.NET Core Identity
- **Image storage:** Cloudinary
- **Email:** Brevo API
- **Frontend:** Razor, Bootstrap, JavaScript
- **Application hosting:** Render
- **Containerization:** Docker

## Run locally

### Requirements

- .NET 10 SDK
- PostgreSQL (local instance or Docker)
- *(Optional)* Cloudinary account for image uploads
- *(Optional)* Brevo API key for account emails

### Configuration

Configure these values in your local environment. Do not commit credentials to the repository.

| Variable | Required | Purpose |
| --- | --- | --- |
| `ConnectionStrings__DefaultConnection` | Yes | PostgreSQL connection string |
| `CLOUDINARY_URL` | No | Cloudinary image storage (required only for uploading covers and avatars) |
| `BREVO_API_KEY` | No | Sending account emails through Brevo |

Example setup in PowerShell:

```powershell
$env:ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=mojabiblioteka;Username=postgres;Password=postgres"
```

### Start the application

Run the following commands from the repository root after setting the required configuration:

```bash
dotnet restore Inzynierka/Inzynierka.csproj
dotnet run --project Inzynierka/Inzynierka.csproj
```

The application will print its local address in the terminal. On startup, database migrations are applied automatically and the data seeder populates categories, sample catalog entries, and character relationships.

On first startup, the application creates a local administrator account for development. Configure a unique password before running the application. Do not use the development account in a deployed environment.

## Project structure

```text
Inzynierka/
├── Controllers/    MVC controllers and application workflows
├── Data/           Entity Framework Core context
├── DataSeed/       Initial and demonstration data
├── Models/         Database entities
├── Services/       Image storage, email and search services
├── Views/          Razor views
└── wwwroot/        CSS, JavaScript and static images
```

## Screenshots

### Homepage
![MojaBiblioteka homepage](docs/screenshots/HomePage.png)

### Catalog search
![Catalog search results](docs/screenshots/CatalogSearch.png)

### Resource details
![Resource details page](docs/screenshots/ResourceDetails.png)

### User profile
![User profile page](docs/screenshots/UserProfile.png)

### Moderation
![Moderation panel](docs/screenshots/Moderation.png)

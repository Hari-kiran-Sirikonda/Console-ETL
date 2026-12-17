# Docker deployment

1. Copy the secret template:

```powershell
Copy-Item .env.example .env
```

2. Edit `.env` and replace the `YOUR_USERNAME` and `YOUR_PASSWORD` values with deployment credentials.

3. Build and start the application:

```powershell
docker compose build
docker compose up
```

The `.env` file is excluded from Git. Do not commit database credentials or connection strings.

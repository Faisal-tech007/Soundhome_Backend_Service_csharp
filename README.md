# SoundHome Accounts service (C#)

Sign-in, prices, checkouts, Premium and fan subscriptions, shows, tickets, the artist earnings account and withdrawals.
Songs, playback and the feed are in the [Music service](https://github.com/Faisal-tech007/Soundhome_Backend_Service_node).

The API is defined in [`openapi.yaml`](openapi.yaml). The app is built on that file, so change it together with the code.

## Run it

With Docker:

```
docker compose up --build
```

Or with the .NET 10 SDK, using Docker only for the database:

```
docker compose up -d database
dotnet run --project src/Accounts
```

It listens on http://localhost:5001. Start the Music service too, on port 5002. Until it answers, events for it wait in the database.

Run the tests with `dotnet test tests/Accounts.Tests` while the database is up. They make their own databases and delete them.

## How money works

- Amounts are whole kobo. Prices and cuts are in the `Pricing` section of `src/Accounts/appsettings.json`. **They are placeholders, not decisions.**
- Every income source lands in one ledger account per artist (`Ledger.cs`). Each transaction adds up to zero, and the database refuses to change or delete ledger rows.
- Premium fees and promotion budgets go into a play pool, and plays are paid out of it. At ₦3 a play, a Premium listener who pays ₦1,500 covers 500 plays a month. Heavier listening makes the pool go negative, so the pay-per-play model needs a decision before launch.
- Payments use a sandbox that moves no money. Outside development the service refuses to start with it. To connect a real provider, implement `IPaymentProvider` in `Payments.cs` and add its signed webhook, which calls `Checkouts.Fulfil`.

## Settings for a real server

`Database`, `MusicServiceUrl`, `ServiceKey` (same as the Music service's `SERVICE_KEY`), `Jwt__PrivateKeyPem` (an EC P-256 private key) and `Payments__Provider`.

Keep `/internal/*` off the public internet.

## Not built yet

A real payment provider, automatic renewals, refunds, email or phone verification, password reset, account deletion (both app stores require it), and ticket scanning at the door.

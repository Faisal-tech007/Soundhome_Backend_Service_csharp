create table users (
  id uuid primary key,
  email text not null unique check (email = lower(email)),
  password_hash text not null,
  display_name text not null,
  premium_until timestamptz,
  created_at timestamptz not null default now()
);

create table refresh_tokens (
  token_hash bytea primary key,
  family uuid not null,
  user_id uuid not null references users,
  expires_at timestamptz not null,
  used_at timestamptz,
  revoked_at timestamptz
);
create index on refresh_tokens (family);

create table artists (
  id uuid primary key,
  user_id uuid not null unique references users,
  handle text not null unique,
  name text not null,
  city text not null default '',
  bio text not null default '',
  created_at timestamptz not null default now()
);

create table payout_accounts (
  artist_id uuid primary key references artists,
  bank_code text not null,
  bank_name text not null,
  account_number text not null,
  account_name text not null,
  updated_at timestamptz not null default now()
);

create table fan_subscriptions (
  user_id uuid not null references users,
  artist_id uuid not null references artists,
  price_kobo bigint not null,
  expires_at timestamptz not null,
  primary key (user_id, artist_id)
);

create table shows (
  id uuid primary key,
  artist_id uuid not null references artists,
  name text not null,
  venue text not null,
  city text not null,
  starts_at timestamptz not null,
  poster_url text, -- from the Music service, which stores the image
  created_at timestamptz not null default now()
);
create index on shows (starts_at, id);
create index on shows (artist_id);

-- held: tickets inside a checkout that is not paid yet.
create table ticket_tiers (
  id uuid primary key,
  show_id uuid not null references shows,
  position int not null,
  name text not null,
  price_kobo bigint not null check (price_kobo > 0),
  capacity int not null,
  sold int not null default 0 check (sold >= 0),
  held int not null default 0 check (held >= 0),
  check (sold + held <= capacity)
);
create index on ticket_tiers (show_id);

create table checkouts (
  id uuid primary key,
  user_id uuid not null references users,
  idempotency_key text not null,
  kind text not null check (kind in ('premium', 'fanSubscription', 'tickets')),
  artist_id uuid references artists,
  show_id uuid references shows,
  tier_id uuid references ticket_tiers,
  quantity int,
  description text not null,
  amount_kobo bigint not null check (amount_kobo > 0),
  cut_kobo bigint not null check (cut_kobo >= 0),
  pay_url text,
  status text not null default 'pending' check (status in ('pending', 'paid', 'expired')),
  created_at timestamptz not null default now(),
  expires_at timestamptz not null,
  paid_at timestamptz,
  unique (user_id, idempotency_key)
);
create index on checkouts (expires_at) where status = 'pending';

create table tickets (
  id uuid primary key,
  code text not null unique,
  checkout_id uuid not null references checkouts,
  tier_id uuid not null references ticket_tiers,
  user_id uuid not null references users,
  price_kobo bigint not null,
  purchased_at timestamptz not null default now()
);
create index on tickets (user_id);

create table promotions (
  id uuid primary key,
  artist_id uuid not null references artists,
  show_id uuid not null references shows,
  idempotency_key text not null,
  budget_kobo bigint not null,
  views int not null,
  created_at timestamptz not null default now(),
  unique (artist_id, idempotency_key)
);

create table withdrawals (
  id uuid primary key,
  artist_id uuid not null references artists,
  idempotency_key text not null,
  amount_kobo bigint not null check (amount_kobo > 0),
  status text not null default 'processing' check (status in ('processing', 'paid', 'failed')),
  bank_code text not null,
  bank_name text not null,
  account_number text not null,
  account_name text not null,
  created_at timestamptz not null default now(),
  finished_at timestamptz,
  unique (artist_id, idempotency_key)
);
create index on withdrawals (created_at) where status = 'processing';

-- Who earns from a song. Filled by song.published events from the Music service.
create table songs (
  id uuid primary key,
  artist_id uuid not null references artists,
  title text not null
);
create table song_shares (
  song_id uuid not null references songs,
  artist_id uuid not null references artists,
  percent int not null check (percent between 1 and 99),
  primary key (song_id, artist_id)
);

-- One row per counted play. A settlement run adds them up into the ledger.
create table plays (
  id uuid primary key,
  song_id uuid not null references songs,
  premium boolean not null,
  gross_kobo bigint not null,
  counted_at timestamptz not null,
  settled_by uuid
);
create index on plays (song_id) where settled_by is null;

-- ---------------------------------------------------------------- ledger
-- Double entry. Every transaction adds up to zero, and nothing is ever changed or deleted.
-- A positive amount means SoundHome owes more to that account's owner.
--   artist:          what an artist can withdraw. Every kind of income lands here.
--   platform:        our cut.
--   playPool:        Premium fees and promotion budgets, which pay for plays.
--   payoutsPending:  withdrawals on their way to a bank.
--   provider:        money held at the payment provider (negative = money we hold).
create table ledger_accounts (
  id uuid primary key default gen_random_uuid(),
  kind text not null check (kind in ('artist', 'platform', 'playPool', 'payoutsPending', 'provider')),
  artist_id uuid unique references artists,
  balance_kobo bigint not null default 0,
  check ((kind = 'artist') = (artist_id is not null)),
  check (kind <> 'artist' or balance_kobo >= 0)
);
create unique index on ledger_accounts (kind) where kind <> 'artist';
insert into ledger_accounts (kind) values ('platform'), ('playPool'), ('payoutsPending'), ('provider');

create table ledger_transactions (
  id uuid primary key,
  reference text not null unique,
  occurred_at timestamptz not null default now()
);

create table ledger_entries (
  seq bigint generated always as identity primary key,
  id uuid not null unique default gen_random_uuid(),
  transaction_id uuid not null references ledger_transactions,
  account_id uuid not null references ledger_accounts,
  amount_kobo bigint not null,
  -- The rest describes the line on an artist's statement and is null elsewhere.
  source text check (source in ('playsPremium', 'playsAds', 'fanSubscription', 'tickets', 'promotion', 'withdrawal')),
  subject text,
  quantity int,
  gross_kobo bigint,
  cut_kobo bigint,
  occurred_at timestamptz not null default now(),
  check (gross_kobo is null or gross_kobo - cut_kobo = amount_kobo)
);
create index on ledger_entries (account_id, seq);
create index on ledger_entries (transaction_id);

create function ledger_apply() returns trigger language plpgsql as $$
begin
  update ledger_accounts set balance_kobo = balance_kobo + new.amount_kobo where id = new.account_id;
  return new;
end $$;
create trigger ledger_apply after insert on ledger_entries for each row execute function ledger_apply();

create function ledger_check_zero() returns trigger language plpgsql as $$
begin
  if (select sum(amount_kobo) from ledger_entries where transaction_id = new.transaction_id) <> 0 then
    raise exception 'ledger transaction % does not add up to zero', new.transaction_id;
  end if;
  return null;
end $$;
create constraint trigger ledger_check_zero after insert on ledger_entries
  deferrable initially deferred for each row execute function ledger_check_zero();

create function ledger_forbid_change() returns trigger language plpgsql as $$
begin
  raise exception 'ledger rows cannot be changed. Post a correcting transaction instead.';
end $$;
create trigger ledger_entries_fixed before update or delete on ledger_entries for each statement execute function ledger_forbid_change();
create trigger ledger_transactions_fixed before update or delete on ledger_transactions for each statement execute function ledger_forbid_change();

-- ---------------------------------------------------------------- events between the services
create table outbox (
  seq bigint generated always as identity primary key,
  id uuid not null default gen_random_uuid(),
  type text not null,
  data jsonb not null,
  occurred_at timestamptz not null default now(),
  delivered_at timestamptz
);
create index on outbox (seq) where delivered_at is null;

create table inbox (
  event_id uuid primary key,
  received_at timestamptz not null default now()
);

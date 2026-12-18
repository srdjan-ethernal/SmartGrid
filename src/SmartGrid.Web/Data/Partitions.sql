-- Podela velikih tabela po mesecima (PostgreSQL 13 ili noviji).
--
-- Pokreće se JEDNOM, rukom, dok aplikacija ne radi, posle rezervne kopije baze:
--     psql -d dms -v ON_ERROR_STOP=1 -f Partitions.sql
-- Posle toga aplikacija sama dodaje mesece unapred (PartitionWatch). Tabela koja je već podeljena se preskače,
-- pa ponovno pokretanje ne smeta. Svaka tabela se prebacuje u svojoj transakciji: ako jedna ne uspe, ostale ostaju kako su.
--
-- Zašto: istorija na 5 minuta, dnevna potrošnja po brojilu (1,6 miliona redova dnevno za EDS) i energija stanica po satu
-- rastu bez kraja. Po mesecima upiti za jedan period čitaju samo svoje mesece, a stari mesec se briše za trenutak.

CREATE OR REPLACE FUNCTION dms_partition(tbl text, col text, pk text) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    old text := tbl || '_old';
    m date;
    last date := (date_trunc('month', now()) + interval '3 months')::date;
    idx record;
BEGIN
    IF EXISTS (SELECT 1 FROM pg_partitioned_table p JOIN pg_class c ON c.oid = p.partrelid WHERE c.relname = tbl) THEN
        RAISE NOTICE '% je već podeljena', tbl;
        RETURN;
    END IF;
    EXECUTE format('ALTER TABLE %I RENAME TO %I', tbl, old);
    EXECUTE format('ALTER TABLE %I RENAME CONSTRAINT %I TO %I', old, 'PK_' || tbl, 'PK_' || old);
    EXECUTE format('CREATE TABLE %I (LIKE %I INCLUDING DEFAULTS INCLUDING IDENTITY) PARTITION BY RANGE (%I)', tbl, old, col);
    -- Ključ podeljene tabele mora da sadrži kolonu po kojoj se deli.
    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I PRIMARY KEY (%s)', tbl, 'PK_' || tbl, pk);
    -- Isti indeksi kao na staroj tabeli, pod istim imenima, da ih migracije prepoznaju.
    FOR idx IN SELECT i.relname AS name, pg_get_indexdef(i.oid) AS def FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid
               JOIN pg_class t ON t.oid = x.indrelid WHERE t.relname = old AND NOT x.indisprimary LOOP
        EXECUTE format('ALTER INDEX %I RENAME TO %I', idx.name, idx.name || '_old');
        EXECUTE replace(replace(idx.def, format(' ON %s ', quote_ident(old)), format(' ON %s ', quote_ident(tbl))),
                        format(' ON public.%s ', quote_ident(old)), format(' ON public.%s ', quote_ident(tbl)));
    END LOOP;
    EXECUTE format('SELECT date_trunc(''month'', min(%I))::date FROM %I', col, old) INTO m;
    m := coalesce(least(m, date_trunc('month', now())::date), date_trunc('month', now())::date);
    WHILE m <= last LOOP
        EXECUTE format('CREATE TABLE %I PARTITION OF %I FOR VALUES FROM (%L) TO (%L)',
                       tbl || '_' || to_char(m, 'YYYY_MM'), tbl, m, (m + interval '1 month')::date);
        m := (m + interval '1 month')::date;
    END LOOP;
    -- Ono što bi došlo posle poslednjeg meseca, dok aplikacija ne doda sledeći.
    EXECUTE format('CREATE TABLE %I PARTITION OF %I DEFAULT', tbl || '_default', tbl);
    EXECUTE format('INSERT INTO %I OVERRIDING SYSTEM VALUE SELECT * FROM %I', tbl, old);
    EXECUTE format('DROP TABLE %I', old);
END $$;

BEGIN;
-- Brojač istorije ostaje gde je bio.
SELECT dms_partition('History', 'Time', '"Id", "Time"');
SELECT setval(pg_get_serial_sequence('"History"', 'Id'), coalesce((SELECT max("Id") FROM "History"), 0) + 1, false);
COMMIT;

BEGIN;
SELECT dms_partition('MeterDays', 'Day', '"Number", "Day", "Probe"');
COMMIT;

BEGIN;
SELECT dms_partition('StationEnergy', 'Hour', '"Station", "Hour", "Probe"');
COMMIT;

DROP FUNCTION dms_partition(text, text, text);

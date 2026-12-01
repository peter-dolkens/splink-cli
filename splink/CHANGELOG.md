# Changelog

## 0.3.0
- `/fast` no longer queues behind slow reads. A full read lends the SP PRO link to a
  waiting `/fast` between its round trips, so a due block sweep (nine round trips) or the
  hourly log check delays it by one round trip at most. Still a single SP PRO session.
- `/fast` reads the SP PRO in one 46-word round trip instead of two. Same fields.
- Fronius requests ask for gzip: about 0.45 KB per reading instead of 1.9 KB.
- Night back-off: while every Fronius inverter is asleep (no AC power, strings near 0 V)
  it is polled every `fronius_idle_interval` seconds (default 30) and the cached reading,
  with its `taken_at`, is served in between. Normal polling resumes on the first poll
  that shows string voltage rising or any power. New options `fronius_idle_interval`
  and `fronius_cache` (the existing 2 s cache).

## 0.2.0
- `/fast` now carries every power figure a dispatcher reacts to: battery volts and
  kW (`battery_volts`, `battery_kilowatts`) alongside SoC, load, battery current and
  charger state, plus each Fronius inverter's AC power (`fronius[].power_watts`,
  `taken_at`) and `solar_total_watts`. A slow inverter can't hold up the SP PRO
  figures: after 1.5 s its previous reading is served, with its own timestamp.
  Energy counters, configuration and the clock stay on `/`.

## 0.1.1
- Fix: after the SP PRO link reconnected, the log watcher kept reading through the old,
  disposed connection, so every full read failed ("Cannot access a disposed object") and
  dropped the link again in a loop until the add-on restarted. Only `/fast` kept working.

## 0.1.0
- First release: `splink serve` as a Home Assistant add-on. Connects over a serial-to-TCP
  adaptor or USB serial, serves the JSON API and `/metrics` on the add-on network at port
  8080 (not published on the host by default), with optional Fronius inverters from the
  options or a `bridge.json` in the add-on config folder.
- Built on the device from the source commit pinned in `build.yaml`.
- splink now handles SIGTERM like Ctrl-C, so stopping the add-on releases the SP PRO
  session cleanly.

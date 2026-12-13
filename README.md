# TypeWhisper NB-modder (Windows)

To lokale tillegg for TypeWhisper på Windows, bygget fra offisiell kilde:

1. **Qwen3 ASR (Local) med norsk i språkvelgeren** — upstream-pluginen (fra
   [TypeWhisper/typewhisper-win](https://github.com/TypeWhisper/typewhisper-win), pinnet commit)
   med én linje til i språkordboka: `nb` → «Norwegian». Versjon 1.2.4.
   Dermed vises norsk (bokmål) som dikteringsspråk, og hintet går videre til modellen —
   relevant for **Rumble-2-Flash INT8** (Reson8 oppgir `nb` som støttet språk).
   Bruk `Automatic` for Qwen-basis-modellene (0.6B/1.7B), som ikke har norsk i sin språkliste.

2. **Pianissimo NO (Local)** — ny plugin, versjon 1.0.0.
   Kjører [KlangAI Pianissimo-no](https://huggingface.co/KlangAI/pianissimo-no-onnx) (INT8 ONNX,
   CC BY 4.0) lokalt på CPU via ONNX Runtime. Norsk bokmål (`nb`) og nynorsk (`nn`) med
   Klangs egen prompt-modell — samme pipeline og avkoding som Klangs Python-loader.
   Modellen (~720 MB) lastes ned fra Hugging Face første gang, med SHA-256-verifisering
   mot pinnet revision.

Begge deler er kun for **Windows-versjonen** av TypeWhisper (portable-pluginformatet).

## Kom i gang (én kommando)

I PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -Command "irm https://raw.githubusercontent.com/Olewol/typewhisper-nb-mods/main/Install-TypeWhisperNbMods.ps1 | iex"
```

Skriptet:
1. Lukker TypeWhisper hvis den kjører (filene er låst mens den går).
2. Sjekker/innstalerer git og .NET SDK 11 (bruker-lokal installasjon hvis SDK mangler).
3. Kloner TypeWhisper-kilden (tynn klone, pinnet commit) til
   `%LOCALAPPDATA%\TypeWhisperNbMods\work`.
4. Legger inn Pianissimo-pluginen og patchen Qwen-pluginen (én linje + versjonsbump).
5. Bygger begge pluginene, tilpasser `minHostVersion` til din TypeWhisper-versjon og
   **installerer dem direkte i profilens plugin-indeks**
   (`%LOCALAPPDATA%\TypeWhisper-WinUI\PluginPackages\installed.json` + `packages\<token>\`) —
   Windows-versjonen har ingen «Install from file» i UI-en. Tidligere indeks og pakker
   sikkerhetskopieres til `%LOCALAPPDATA%\TypeWhisperNbMods\backup-<tidspunkt>` først.
   (Zip-kopier av begge pakkene legges også i `…\TypeWhisperNbMods\out` som fallback.)

Deretter:
1. Start TypeWhisper og sjekk **Settings → Plugins**: «Qwen3 ASR (Local)» 1.2.4 og
   «Pianissimo NO (Local)» 1.0.0 skal ligge der. Slå på Pianissimo hvis bryteren står av.
2. **Pianissimo NO (Local)**: last ned modellen (~720 MB), velg den som provider.
   Dikteringsspråk: `nb` eller `nn`.
3. **Qwen3 ASR (Local)**: velg «Rumble-2-Flash INT8» — språkvelgeren tilbyr nå `nb`.

Kjør skriptet på nytt når som helst; det er idempotent (bygger fra pinnet kilde hver gang).

### Alternativ uten én-linja

```powershell
git clone https://github.com/Olewol/typewhisper-nb-mods
cd typewhisper-nb-mods
powershell -ExecutionPolicy Bypass -File .\Install-TypeWhisperNbMods.ps1
```

## Angre

Installer de originale versjonene fra **Settings → Discover plugins** i TypeWhisper.
Ingenting annet på maskinen endres av skriptet.

## Lisenser og kreditering

- TypeWhisper og dens plugin-SDK/-host: GPL-3.0 (upstream). Qwen-pluginen her er en direkte
  modifikasjon av upstream-kode på pinnet commit.
- Pianissimo-modellen: Klang AI AB, CC BY 4.0 — se pluginens `THIRD-PARTY-NOTICES.md`.
- ONNX Runtime: Microsoft, MIT.
- Rumble-2-Flash / Qwen3-ASR: Apache-2.0 (Reson8 / Qwen Team), lastes ned av TypeWhisper selv.

Modellvelsigninger og øvrig bakgrunn: `plugins/TypeWhisper.Plugin.PianissimoLocal/` i dette repoet.

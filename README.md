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

## Anarlog via TypeWhisper-broen

Med broen kan **Anarlog** (Custom/Deepgram-endpoint) transkribere lokalt — helt uten sky:

- **Pianissimo kjører lokalt inne i selve broen** (samme recognizer-kode som TypeWhisper-pluginen,
  kjørt i bro-prosessen). TypeWhisper trenger ikke å kjøre for møter, og diktering i TypeWhisper
  kan gå samtidig (TypeWhisper serialiserer per motor internt; republikk av samme motor i kø — møter
  via broen unngår den køen). Første møte laster ned modellen (~720 MB) til
  `%LOCALAPPDATA%\TypeWhisperNbMods\anarlog-bridge\models\`.
- **Rumble/Qwen** går fortsatt via TypeWhisper-API-et (ingen lokal backend for den ennå):
  krever TypeWhisper kjørende med modellen lastet inn og **Settings → Advanced → API server →
  Enable HTTP API** på. Broen leser `api-discovery.json` selv (port + evt. token).

Slik gjør du det:

1. Kjør broen fra repo-mappen:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Start-AnarlogBridge.ps1
   ```
   (Standard: Pianissimo lokalt. `-Backend typewhisper` tvinger alt via TypeWhisper;
   `-Model rumble` setter standardmodell til Rumble. Vinduet må stå åpent.)
2. I Anarlog: **Settings → Transcription → Configure Providers → Custom**
   - Base URL: `http://localhost:8731/v1`
   - API-nøkkel: *(tom)*
   - Model being used: `pianissimo-no` (Pianissimo, lokalt) eller `rumble-2-flash` (via TypeWhisper) —
     modellnavnet styrer backend per opptak, uten restart av broen.
3. **Pseudo-live under møtet:** Broen aksepterer Anarlogs live-WebSocket, transkriberer
   lyden i intervaller (standard 20 s, `-LiveInterval 5–120`; også ved stille punkter)
   og sender ferdige resultater underveis — teksten dukker opp i blokker i Anarlog mens
   møtet går, med batch-modellens kvalitet (ord-tidsstempler er tilnærmet jevnt fordelt
   per segment). Ingen taleretiketter. Etter-recording-batch fungerer som før hvis din
   bygg venter på den (høyreklikk på Transcript → *Re-transcribe* bruker samme endepunkt).
   Stereo opptak (mikrofon + annen lyd) splittes i to kanaler hvis `ffmpeg` er på PATH
   (`winget install Gyan.FFmpeg`); uten ffmpeg mikses stereo ned i broen (krever WAV).
4. Feilsøking: 502 fra broen = backend nås ikke (for Rumble: sjekk at TypeWhisper kjører,
   API er på, og modellen er lastet). Bro-vinduet logger hvert kall med backend/modell/språk.

### Sammendrag/chat (Intelligence) lokalt og billig

Anarlog har innebygd støtte for **Ollama** under *Settings → Intelligence* — ingen bro trengs:

```powershell
winget install Ollama.Ollama
ollama pull qwen3:4b
```

Velg deretter Ollama + `qwen3:4b` som Intelligence-modell i Anarlog. En 4B-modell (Q4, ~2,5 GB)
er rask nok til sammendrag/titler/chat på vanlig bærbar: et timetime-møte som sammendrag tar
typisk 1–4 minutter på CPU (mindre med GPU), chat-svar noen sekunder. For svak kvalitet ved
behov: `qwen3:8b` (~5 GB) eller `gemma3:4b` som alternativ. Alt går lokalt, ingen per-minutt-kostnad.
(Anarlog Cloud/Auto er alternativet hvis du vil ha null oppsett og best kvalitet mot betaling.)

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

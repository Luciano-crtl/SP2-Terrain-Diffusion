# SP2 Terrain Diffusion — notas para o Claude

Mod BepInEx 5 (Mono, netstandard2.1) para SimplePlanes 2 que gera terreno infinito ao vivo com o Terrain Diffusion
(xandergos, modelo de 30 m). GUID `com.luciano.sp2terraindiffusion`. Textos do mod em inglês; conversa com o usuário em
português. Só singleplayer na v1; uso próprio (instalador depois).

Plano completo e decisões da entrevista:
`C:\Users\lucia\.claude\plans\c-users-lucia-downloads-easti-concurrent-parasol-of-927e3b5b-c32c-4e55-bcf1-9357da6bd0a0.md`.
Guia geral de mods SP2: `C:\Users\lucia\source\repos\Armor Mod\CREATE_SP2_MOD.md`.

## Regras
- Testar só na cópia de dev `C:\Geral\SP2_ALT`. Nunca escrever na instalação da Steam (o csproj recusa).
- O build copia a DLL para `C:\Geral\SP2_ALT\BepInEx\scripts`; no jogo, F6 (ScriptEngine) recarrega. Nunca deixar a
  mesma DLL em `plugins` e `scripts`.
- SP2Bridge só com "sim" explícito do usuário a cada vez.
- Commits só locais, sem push.
- Ler o código decompilado antes de supor API: `ilspycmd -p -o <dir> "<Managed>\Game.dll"` (decompile antigo em
  `C:\Users\lucia\AppData\Local\Temp\claude\s\085460530535\scratchpad\gamesrc\`, pode sumir).
- Todo número ajustável em `Config.Bind`; todo membro usado por nome/reflection entra no `CompatibilityCheck`.
- Nada de `FindObjectsByType`/`AccessTools.TypeByName` em código periódico; medir antes de pôr trabalho na main thread.
- `Game` colide com um namespace: escrever `Assets.Scripts.Game.Instance` por extenso.
- Dizer sempre o que foi testado no jogo e o que só compila (o Claude não roda o jogo).

## Build
```
dotnet build plugin/SP2TerrainDiffusion/SP2TerrainDiffusion.csproj -c Release
```
`GameDir` padrão = `C:\Geral\SP2_ALT` (outro: `GameDir.props` ou `-p:GameDir=`). `-p:DeployDir=NONE` compila sem copiar.

## Estrutura (plugin/SP2TerrainDiffusion)
- `Plugin.cs` entrada, config, Update/OnDestroy (F6). `Log.cs` prefixos.
- `Compat/` `CompatibilityCheck` ([COMPAT]) e `Patcher` (Harmony id único por cópia).
- `Ui/` `UiPatches` (Start do menu + LoadXml/GetScriptType), `MainMenuButton` (card WORLDS no fly-dialog-panel + label
  "World: ..."), `WorldsUi` (layouts e abertura), `WorldsDialogScript` (lista), `WorldEditorDialogScript` (criação/edição),
  `PanelBuilder` (copiado do SP2-Server-Mod).
- `Worlds/` `WorldDefinition` (+ `WorldLimits`), `WorldStore` (`BepInEx\TerrainDiffusion\worlds\<id>\world.json`,
  `state.json` = mundo atual), `Pregen` (pré-geração: server -> `/world/open` -> `/pregen` -> polling; mantém o mundo aberto no servidor), `MiniJson`/`Json` (do Ravenfield).
- `Flow/` `SceneFlowPatches` (prefix `SceneManager.OnSceneLoading`, botões solo/multiplayer), `WorldSession`.
- `Addons/` `AddonRegistry` (East Island `com.user.sp2.eastisland`, Classic Islands `rygar.sp2.island.*`), `AddonSwitch`
  (liga/desliga por voo, só em memória), `VanillaFootprint` (`<data>anilla_footprint.json`).
- `TdConfig.cs` config do lado do voo (Test terrain, Spawn, Look, Wind, Footprint, Server, Generated ground).
- `Backend/` `ServerApi` (HttpWebRequest no thread pool, Proxy=null, KeepAlive=false), `ServerProcess` (adota quem responde
  `/health` na porta; senão inicia `.venv\Scripts\python.exe -I run_server.py --parent-pid`; job object kill-on-close;
  `/shutdown` em `Application.quitting` só se o pai for este jogo; F6 só desengancha).
- `Maps/` `TdMap` (MapId `TD_<id>`, raiz vazia + `LevelSandboxScript`), `StartLocations` (`td-spawn`, `td-air`; rotação = heading do spawn).
  `TdMap.Spawn` lê `worlds\<id>\spawn.json` (seed e `blocks\key.json` precisam bater).
- `Ground/` `TdFlight` (ciclo do voo: Test / Generated / Hybrid, adota o voo após F6), `Streamer` (quadtree alinhada aos
  blocos: L0 7,68 km 257² = amostras do bloco com colisão; L1 15,36 km, L2 30,72 km, L3 61,44 km com 65² da grade baixa;
  um nó só sai quando o que o cobre está pronto; preparo em workers, aplicação com orçamento, pool por nível),
  `GroundData` (`LowGridStore` 65²/bloco, `HybridMask`, `StreamField`), `Splat` (altura/declive -> layers), `BlockTerrain`
  (blocos 513² float32) + `SpawnInfo`, `TestTerrain`, `TerrainLook` (MicroSplat do `SPNIsland`), `GameTerrainRegistry`
  (`ProximityLoader.Terrains` + eventos Loaded/Unloaded por reflection), `SpawnGuard`.
- `Wind/` `WindHeightmapFeeder` (janela móvel do slope wind, troca por reflection, libera 3 frames depois),
  `ThermalSpawner`, `WindProbe`.
- `server/` (Python): `run_server.py` (entrada; com `--log` manda stdout/stderr para `server.stderr.txt`),
  `sp2td/server.py` (ThreadingHTTPServer + 1 worker de GPU com fila de prioridade; `/health`, `/world/open|close`, `/pregen`,
  `/spawn`, `/block`, `/lowres`, `/shutdown`; API 2), `sp2td/blocks.py` (formato, cache em disco, busca do spawn). Bloco (bi,bj): pixel inicial
  (bi*512-256, bj*512-256), X = j*30, Z = -i*30, linha 0 = norte, bordas compartilhadas. Grade baixa = amostras a cada 8 px
  (do bloco, ou do canal 4 dos latentes: pixel latente p centrado no nativo 8p+3,5; RMS 30–46 m contra o bloco).

## Estado das fases
- P0 scaffold e P1 menu de Mundos: **testados no jogo em 07/12/2026** (Player-prev.log): COMPAT 27/27, 8 patches,
  card WORLDS, diálogo, criar/apagar/selecionar mundo, "Enter now" e o hook `[FLOW] Terrain loading: world ...
  (Hybrid) -> Default Map` funcionaram, sem exceções. Ainda não visto: `[TD] unloaded` num F6 dentro da mesma sessão.
- P2 benchmark: concluído, ver `server/BENCH.md`. Decisão: **ONNX Runtime DirectML** (export oficial
  `xandergos/terrain-diffusion-30m-onnx@ad2df557`, pesos pré-dobrados, shapes fixos, perfil de VRAM automático
  `sp2td/profiles.py`; RX 7600 = `high`). 4,0 s área fria / 1,05 s vizinha / 3,7 GB VRAM, contra 13,4 s / 1,37 s /
  7,2 GB do torch-DML. Sem impacto mensurável no frame do SP2. ORT-DML = ORT-CPU (≤ 3 cm). torch-DML só serve com
  `patch_for_dml`; fp16 descartado. GPU: undervolt causou timeouts do driver (evento 4101); com tensão padrão +
  limite de potência, nenhum. O servidor precisa recriar a sessão em "device removed".
- P3 modos de mapa e sondas: **testada no jogo em 07/12/2026** (LogOutput.log): COMPAT 63/63, 9 patches, mapa
  `TD_<id>` com 2 start locations, MicroSplat `MS_SPN_High` do `SPN_0_0` (12 layers; nenhum mapa por ilha em uso),
  ilha 3×3 construída em 682 ms, avião nasceu no chão, janela de vento 512² (53 ms fora da main thread, 0,7 ms para
  instalar; a cena procedural já tem um `WindHeightmapSource`), térmica e sonda com vento calmo = 0 (sustentação na
  crista ainda não vista com vento), footprint gravado (1 ilha, área 16,2 × 48,6 km). O cinza-azulado visto a 5 km é
  névoa; de perto a textura está normal. A IA lê `ProximityLoader.Terrains` e monta um resumo 16×16 por terreno sob
  demanda (então vê nossos tiles); disparamos Loaded/Unloaded para ela esquecer o resumo de um tile reaproveitado. Liga/desliga dos mods de ilha não testado (nenhum instalado no SP2_ALT).
- Aberto: o usuário viu o FPS cair já no menu depois de carregar a DLL. O `Update` do mod é trivial; o F6 recarrega
  também Armor Fragments, SP2 Optimization e UI Editor. Linha `[PERF] own Update` (a cada `Debug/PerfLogSeconds`)
  adicionada para medir; teste A/B com `General/Enabled=false`.
- P4 servidor MVP: **testada no jogo em 07/12/2026**: servidor iniciado e adotado após F6, pré-geração 25 blocos em ~19 s,
  spawn em terra (−2,3, 5,3) km, 25 tiles em 998 ms na main thread, voo a 40+ FPS com `[PERF] own Update` ~0,008 ms.
  Correções depois do teste: HTTP por socket cru (o `HttpWebRequest` do Mono não recebia resposta), sondas de `/health`
  tolerantes durante o carregamento do modelo, diálogo de apagar mundo fecha (`OkayClicked` com handler não fecha sozinho).
  Medido na linha de comando: Servidor: rede carregada
  em 3–8 s, bloco frio 4,1 s, vizinhos 0,3–1,9 s, disco 16 ms; troca de mundo descarta a fila do anterior e não grava
  bloco velho na pasta nova; spawn exige 1 km de terra (fallback leniente ao fim da pré-geração, senão água). A fórmula
  de amostragem do C# foi conferida em Python contra o spawn (exata). Bordas entre blocos vizinhos diferem até 27 cm.
  Logs esperados: `[SERVER] started the generator`, `[PY] pipeline ready in Xs on dml`, `[PREGEN] ... ready`,
  `[FLOW] '<mundo>' starts at ...`, `[GROUND] generated ground around the start ...`, `[NET] block (bi,bj) ...`.
- P5 streaming: **só compilado** (07/12/2026); servidor `/lowres` testado na linha de comando (do bloco 16 ms, de latentes
  1,3–2,3 s, cache em disco). Simulação em Python da seleção: 40–55 tiles (L0 4–16), cobertura exata, até 8 tiles novos/s a
  300 m/s. "Vanilla + procedural" agora pré-gera e voa com o streamer + `HybridMask` (área vanilla −800 m, margem de mar,
  rampa), vento das ilhas devolvido perto delas. Logs esperados: `[STREAM] start at ...`, `[STREAM] tiles L0 n / L1 n ...
  main-thread apply avg/max, hitches>16ms`, `[NET] block ... km away`. Não feito: costura entre níveis (frestas em T),
  trocar a grade latente por blocos ao longe só no L1.
- P6 em diante: pendentes (ver plano).

## Fatos do jogo usados (verificados no decompile)
- Menu: `MainMenuUIScript.Start` carrega `Xml/MainMenu/MainMenuUI`; campo privado `_context` (WidgetContext);
  `fly-dialog-panel` tem os cards `btn btn-primary fly-button`; `OnCloseFlyDialogClicked(Widget)` fecha o diálogo.
- `SceneManager.OnSceneLoading(string)` (privado) roda em toda troca de cena, antes de copiar `CurrentMap.Name`.
  `LoadFlight(string returnScene = null, string selectedCraftId = "__editor__.xml")`.
- `UserInterface.CreateDialog<T>(path)`, `CreateMessageDialog(MessageDialogType.OkayCancel, msg, title, okay)`;
  `MessageDialogScript.OkayButtonText`, `UseDangerButtonStyle`.
- Juicy: `WidgetContext.CreateWidget(XElement, Widget parent, Stylesheet)`, `AnchorPreset.MiddleCenter` existe.
- Mapa: `LevelLoaderScript.Awake` chama `CurrentMap.LoadMap(CurrentLevel)`. `OnSceneLoading` põe `DefaultMap` de volta
  se `CurrentLevel` for null (por isso setamos `LevelDatabase.GetLevel("LevelSandbox")` antes). Com nome de mapa
  diferente de "Default Map", `ProximityLoadedObject.Awake` se destrói (ilhas vanilla somem).
- Start locations: `StartLocationManagerScript.Initialize` pega `LocationSettings.GetAvailableLocations(MapId)`;
  `GetCurrentStartLocation` = selecionada ou `[0]`. `RegisterDefaultLocation` loga erro se o id repetir. Posições
  absolutas. O construtor de 8 args deixa `MaxDistributionAmount`=0 (setar 50).
- Spawn: `PositionAtLocationInternal(StartLocation, ...)` -> `RepositionWorld` -> `ProximityLoader.UpdateAll` ->
  `RepositionOnGround` (raycast máscara 9441296, inclui layer 20).
- Floating origin: move os filhos diretos de `FloatingOriginScript.Instance.transform` (posição dupla rastreada).
  `Utility.GetHeightAboveTerrain` e a IA usam `ProximityLoader.Terrains`.
- Slope wind: `ResolveWindJob` amostra `uv = (xz_abs - WorldOrigin)/WorldSize`, `v = 1 - v` (linha 0 = norte),
  fora de [0,1] = zero; precisa de vento ambiente. `WindHeightmapSource` só mede no 1º `TerrainProximityLoaded`
  (pula se `_hasCalculatedDimensions`). Térmica: `WindZoneVolume` `_type=Thermal`, caixa no chão esticada até a base
  das nuvens (`ScaleToHeight` usa `transform.parent.lossyScale`).
- Mods de ilha: East Island lê `static EastIsland.Cfg.Enabled` a cada 0,5 s e recusa `ModMap` (não o nosso
  `TdMap`); Classic Islands lê `[Island] Enabled` no início do voo e exige MapId `DefaultMap`.

## Não testado / dúvidas abertas
- Posição do label "World: ..." (anchor BottomRight, position -55 135) pode colidir com o texto FLY.
- Se o diálogo de edição empilhado sobre a lista (ambos modais) se comporta bem.
- Se o sprite `Sprites/Menu/IconFlySolo` reaproveitado no card fica OK (talvez trocar por outro ícone).

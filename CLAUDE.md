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
- Commits só locais; push (origin = github.com/Luciano-crtl/SP2-Terrain-Diffusion, público) só quando o usuário pedir.
- Ler o código decompilado antes de supor API: `ilspycmd -p -o <dir> "<Managed>\Game.dll"` (decompile antigo em
  `C:\Users\lucia\AppData\Local\Temp\claude\s\085460530535\scratchpad\gamesrc\`, pode sumir).
- Todo número ajustável em `Config.Bind`; todo membro usado por nome/reflection entra no `CompatibilityCheck`.
- Nada de `FindObjectsByType`/`AccessTools.TypeByName` em código periódico; medir antes de pôr trabalho na main thread.
- `Game` colide com um namespace: escrever `Assets.Scripts.Game.Instance` por extenso.
- Dizer sempre o que foi testado no jogo e o que só compila (o Claude não roda o jogo).

## Tempo de comandos (orientação, não regra rígida)
Nas sessões até 11/12/2026, cerca de metade do tempo foi gasto em comandos. Quando fizer sentido:
- Tarefas longas (modelo, Unity, muitos blocos) em segundo plano, seguindo com outra parte; o limite de uma chamada é 10 min.
- Durante o trabalho, só os testes ligados à mudança; todos no final.
- Juntar as edições de C# antes de compilar.
- Várias medições no mesmo processo Python: importar numpy e numba custa ~1 s, e carregar as redes, vários segundos.
- Bash em vez de PowerShell (abre em ~0,1 s contra ~1 s) e comandos pequenos juntos numa chamada.

## Build
```
dotnet build plugin/SP2TerrainDiffusion/SP2TerrainDiffusion.csproj -c Release
```
`GameDir` padrão = `C:\Geral\SP2_ALT` (outro: `GameDir.props` ou `-p:GameDir=`). `-p:DeployDir=NONE` compila sem copiar.

## Estrutura (plugin/SP2TerrainDiffusion)
- `Plugin.cs` entrada, config, Update/OnDestroy (F6). `Log.cs` prefixos.
- `Compat/` `CompatibilityCheck` ([COMPAT]) e `Patcher` (Harmony id único por cópia).
- `Ui/` `FlightPanel` + `FlightPanelScript` (painel de voo, P14), `UiPatches` (Start do menu, menu de voo + LoadXml/GetScriptType), `MainMenuButton` (card WORLDS no fly-dialog-panel + label
  "World: ..."), `WorldsUi` (layouts e abertura), `WorldsDialogScript` (lista), `WorldEditorDialogScript` (criação/edição),
  `PanelBuilder` (copiado do SP2-Server-Mod).
- `Worlds/` `WorldDefinition` (+ `WorldLimits`), `WorldStore` (`BepInEx\TerrainDiffusion\worlds\<id>\world.json`,
  `state.json` = mundo atual), `Pregen` (pré-geração: server -> `/world/open` -> `/pregen` -> polling; mantém o mundo aberto no servidor), `MiniJson`/`Json` (do Ravenfield).
- `Flow/` `SceneFlowPatches` (prefix `SceneManager.OnSceneLoading`, botões solo/multiplayer), `WorldSession`.
- `Addons/` `AddonRegistry` (East Island `com.user.sp2.eastisland`, Classic Islands `rygar.sp2.island.*`), `AddonSwitch`
  (liga/desliga por voo, só em memória), `VanillaFootprint` (`<data>\vanilla_footprint.json`; `ReservedArea` = união dos
  bounds das ilhas), `ReservedZones` (zonas mandadas ao servidor + chave de geração).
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
- `Civil/` `GamePieces`, `HangarDoor`, `RunwayMesh`, `PieceShow` (mostruário), `Airfields` (aeroportos do servidor, C3), `AirportPlan`, `PavementMesh`, `Airports` (C4), `RoadNet`, `RoadMesh`, `Roads` (C5), `Villages` (C6a), `HouseMesh`, `Houses` (C6b), `Farms`, `FieldMesh`, `Fields`, `CropArt`, `FarmThings`, `RoadWater` (C6c), `Things`, `YardMesh`, `Streets`, `StreetMesh`, `StreetLights`, `NightMesh`, `Smoke` (C6d).
- `Ground/` (P15) `Biomes`, `TreeModels`, `TreePlanter`, `TreeStreamer`; `Buffers` (vetores reaproveitados), `DetailDistances`, `TilePicture`.
- `Wind/` `WindHeightmapFeeder` (janela móvel do slope wind, troca por reflection, libera 3 frames depois; `OursInstalled`),
  `ThermalSpawner`, `WindProbe`.
- `Water/` `RiverStreamer` (fitas dos rios, só quando o Crest não tem níveis), `CrestWater` (`LevelLodInput` do Crest em modo Texture, por reflection), `WaterStreamer` (água elevada dos
  blocos perto da câmera), `TestLakeWater` (lago de teste). Ver P7 abaixo.
- `WorldMap/` `MapOverlay` (mapa na tecla M: canvas uGUI próprio por cima de tudo, fundo com `MapInput` que come
  arrastar/roda/duplo clique para a câmera do jogo não mexer; tiles `RawImage` de 256² RGB24, ancestral mais grosso
  desenhado por baixo enquanto o nível atual chega; nível = floor(log2(m/px ÷ espaçamento) + `DetailBias`); seta do
  avião = `LocalPlayer.GlobalPosition` + `Aircraft.OrientedCenterOfMassRigidBodies.forward`; config `[Map]`).
- `server/` (Python): `run_server.py` (entrada; com `--log` manda stdout/stderr para `server.stderr.txt`),
  `sp2td/server.py` (ThreadingHTTPServer + 1 worker de GPU com fila de prioridade; `/health`, `/world/open|close`, `/pregen`,
  `/spawn`, `/block`, `/lowres`, `/fine`, `/water`, `/rivers`, `/map/tile`, `/map/info`, `/map/probe`, `/airfields`, `/shutdown`; API 20), `sp2td/blocks.py` (formato, cache em disco, busca do spawn). Bloco (bi,bj): pixel inicial
  (bi*512-256, bj*512-256), X = j*s, Z = -i*s (s = 30 m × escala horizontal), linha 0 = norte, bordas compartilhadas. Grade baixa = amostras a cada 8 px
  (do bloco, ou do canal 4 dos latentes: pixel latente p centrado no nativo 8p+3,5; RMS 30–46 m contra o bloco).
  Layout (P6): `settings.py`, `noise.py`, `tectonics.py`, `lake.py`, `pipeline.py`; célula grossa = 256 px nativos.
  `tools/preview_layout.py` (PNGs; `--model` roda a rede), `tests/` (unittest, sem pytest no venv).
  Hidrologia (P7): `sp2td/hydrology.py` (mapa grosso; tiles `worlds/<id>/hydro/<digest>/h_u_v.npz` e `gates.txt` ao
  lado), `sp2td/drainage.py` (P8: plano de rios e lagos por região de 8×8 blocos no chão de 240 m; `g_a_b.npy`,
  `e_*.npz`, `p_u_v.npz`), `sp2td/valleys.py` (P8: vales, leitos e lagos nos blocos; `blocks/v_bi_bj.f32` ou `.none` =
  níveis para o Crest, `blocks/r_bi_bj.bin` = linhas dos rios). O `rivers.py` da P7 saiu.
  Mapa: `sp2td/maptiles.py`. Nível L: 1 px do mapa = 2^L px nativos, tile (tx,ty) começa no pixel nativo
  (ty·256·2^L, tx·256·2^L), RGB cru com linhas sul→norte. Fonte por nível: L0 blocos, L1–3 grades baixas, L4–8 mapa grosso
  em unidades de 48² células (job `mapcoarse`, `worlds/<id>/map/<digest>/c_u_v.npy`: elevação, temperatura, chuva), L9+
  contorno tectônico na CPU. Jobs do mapa: `PRIO_MAP` (a mais baixa), o mais novo primeiro, no máximo `MAP_QUEUE_CAP`
  distintos; vão para o cache normal do mundo. `map.version` sobe a cada job pronto; `since=<versão>` responde 304.
  Placas: `tectonics.plates_view` / `plate_centres`. Geologia: `geology.Geology` (classes, `rock_relief`), camada `geology`. Camada `input` ("Model input"): `Layout.conditioning_elevation(ci, cj)`
  = canal 0 do condicionamento (tectônica + lago, antes do sqrt e do exagero), uma cor por célula grossa em faixas
  (`maptiles.INPUT_BANDS` = `InputBounds`/`InputColours` no `MapOverlay`); até L6 todas as células, acima 64² amostras por
  tile; `/map/probe?world&x&z` dá o valor sob o cursor. Ilhas vanilla no mapa: `vanilla_heightmap.f32` (mip 0 do slope wind,
  gravado pelo `VanillaFootprint` quando o vento ainda é o do jogo). `tools/preview_map.py` renderiza tiles sem o jogo.
  CPU (`sp2td/cpu.py`): `run_server.py` limita os pools de threads (OMP/OPENBLAS/MKL/NUMEXPR, `--cpu-threads`, padrão 2)
  antes de importar NumPy; `server.py` aplica `--cpu-priority` (padrão `below_normal`, `SetPriorityClass`) e
  `--map-jobs` (semáforo dos renders do mapa, padrão 1; threads do mapa em `THREAD_PRIORITY_LOWEST`); sessões ORT sem
  spinning (DML: 1 thread intra-op). Plugin: `[Server] CpuPriority`, `CpuThreads` (1..16), `MapCpuJobs` (1..8), `FinishJobs` (1..8), `Precision`.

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
- P5 streaming: **testada no jogo em 07/12/2026** pelo usuário ("tudo funcionando", só o tamanho do lago errado). Servidor
  `/lowres` na linha de comando: do bloco 16 ms, de latentes 1,3–5,7 s. Simulação da seleção: 40–55 tiles (L0 4–16),
  até 8 tiles novos/s a 300 m/s. Logs: `[STREAM] start at ...`, `[STREAM] tiles L0 n / L1 n ... hitches>16ms`,
  `[NET] block ... km away`. Costura entre níveis (09/12/2026, **só compilado**): o tile mais fino toma, no lado que
  encosta num mais grosso, a borda do grosso (vértices a cada 4 << nível px nativos, calculados como o `Prepare` do grosso:
  amostra da grade baixa, piso do mar, mask; interpolação linear). `StitchFor` usa o vizinho desejado só quando ele já
  está desenhado (senão mantém o atual enquanto o antigo existir); `CheckSeams` (a cada seleção) marca `seamRebuild`;
  redesenho só das bordas = 4 `SetHeights` de uma linha, sem splat, se a faixa vertical (agora com folga de 2 m + 10 %)
  não mudou; grosso redesenhado com dados novos marca os finos costurados a ele. Log: `seams redrawn n` no `[STREAM]`.
  No jogo (09/12/2026) ainda sobravam furos em pontilhado nas costuras ao longe: a Unity simplifica a malha (pixel
  error) e só mantém bordas iguais entre terrenos conectados do mesmo grupo. Saias (**só compilado**): faixa vertical
  de `[Streaming] SkirtDepth` m (150; 0 = desliga) pendurada em cada borda do tile, malha filha sem colisor, URP Lit
  na cor `SkirtColor`, refeita em todo Apply e no redesenho só das bordas. 1ª versão saiu preta (triângulos dos dois
  lados com RecalculateNormals = normais nulas); agora normais para cima, cor por vértice (chão ou neve pela altura
  vs `SnowLine`) com `Particles/Simple Lit` (fallback Lit). Log: `[STREAM] tile edge skirts drawn with <shader>`.
  Bug achado depois: no Hybrid nosso tile disparava o 1º `TerrainProximityLoaded` e o `WindHeightmapSource` media a área
  dele (7,68 km) em vez das ilhas; o `vanilla_footprint.json` gravou essa área e o `HybridMask` a usava. Corrigido na P6.
- P6 layout: **só compilado + testado offline** (07/12/2026). Servidor: `sp2td/settings.py` (`WorldSettings`, `Zone`,
  digest no `key.json`), `noise.py` (hash/value noise/fBm vetorizados, determinísticos), `tectonics.py` (Voronoi com warp em
  2 escalas, 9 placas vizinhas com pesos suaves, bordas por par de placas, anel continental em volta do lago; recalibrado
  depois contra a Terra, ver abaixo), `lake.py` (margem = nível de distância ao retângulo com warp,
  ruído e relevo; água garantida até 0,5 × tamanho; cap por soft-min: leito até −400 m, faixa costeira), `pipeline.py`
  (`TdWorldPipeline`: condicionamento tectônico + clima com chuva orográfica; mapa grosso puxado para água no lago;
  `Layout.finish_block/grid` = exagero vertical + cap do lago). API 3, versão 0.6.0. Testes `server/tests/test_layout.py`
  (unittest, 9 ok em 41 s): sem terra nas zonas + margem, margem segue o menu (5/25/100 km), bordas e grade baixa batem.
  Ponta a ponta por HTTP (porta 47862, pasta temporária): sem terra a 2,5 km da área vanilla com lago de 5 km, lowres =
  bloco, trocar o lago apaga os blocos (4 arquivos). Previews com o modelo em `server/tools/previews` (mundo do usuário,
  placas 300 km, lago 5 km): continente com o lago no centro. Bloco frio ~8 s com o jogo aberto (GPU dividida).
  Plugin: `Addons/ReservedZones` (vanilla = união dos `bounds` do footprint; East Island pelo cfg `CenterEastMeters`/
  `CenterNorthMeters`/`SizeScale` ~120×84 km; Classic Islands pelo cfg `CenterX/CenterZ` ± `ClassicIslandHalfKm`),
  `/world/open` manda `settings` + `genKey` (SHA1 de `GenerationKey()` + zonas), `BlockTerrain` só lê do disco se
  `key.json.client` bate, `BlockTerrain.Spacing` = 30 m × escala horizontal, `HybridMask` só afunda a área vanilla,
  `GameTerrainRegistry` segura nossos tiles até o vento medir as ilhas (`RegisterWaitSeconds`).
  Logs esperados: `[PREGEN] ... key <hex>`, `[PREGEN] reserved: lake 'vanilla' ...`, no servidor `[WORLD] ... settings:`,
  `[STREAM] the vanilla islands' slope-wind area is measured: n held tile(s) ...`.

- Mapa (tecla M): **só compilado + testado offline** (08/12/2026). Servidor: tiles por HTTP numa porta de teste (200 com
  X-Quality/X-Final/X-Version, 304 com `since`, 409 para outro mundo); com o modelo (jogo aberto): L6 do mapa grosso, L3
  das grades baixas e L0 dos blocos ficaram finais; render 40–230 ms por tile, placas ~105 ms. Testes 9/9 ok. Plugin
  compila sem avisos. Não visto no jogo: o canvas por cima da UI, se ele bloqueia a câmera, a fonte `LegacyRuntime.ttf`,
  a tecla M (pode colidir com algum atalho do jogo; `[Map] Key`), a seta do avião e o `[FOOTPRINT] vanilla heightmap`.
  Logs esperados: `[MAP] opened on world '<id>'`, no servidor `[MAP] coarse unit (u,v) ...`.
  Modo "Model input" (08/12/2026, **só compilado + testado offline**): tiles e `/map/probe` por HTTP numa porta de teste,
  canal idêntico ao do pipeline (teste `ModelInputView`), 10/10 testes; tile 25–180 ms na CPU, sem GPU. Não visto no jogo:
  a legenda, o filtro Point dos tiles e a leitura sob o cursor.

- Calibração das placas com a Terra: **só offline** (08/12/2026). `server/tools/earth_calibration.py` (`earth` uma vez,
  `ours --tag X`, `compare --tag X` -> `server/data/earth/calib/calibration_X.png`). Dados em `server/data/earth/` (fora
  do git): ETOPO 2022 60" bed, PB2002 steps (Bird 2003), CRUST1.0 `CNtype1-1.txt`. Escala: a célula grossa do modelo de
  30 m é 9 px ETOPO 30" = 8,34 km da Terra; a nossa é 7,68 km × escala, então `tectonics.EARTH_KM` = 0,921 km de jogo
  por km da Terra. Elevação = média por célula no domínio sqrt (canal 0). `tectonics.py` reescrito: 36 pares das 9
  placas, distância assinada à bissetriz em km da Terra, adjacência no pé; força por par de cauda longa; idade do fundo
  oceânico pela distância às dorsais + curva idade-profundidade (`ocean_depth`); perfis-alvo de colisão, subducção sob
  continente, arco de ilhas, dorsal, rift e transformantes ajustados às medianas da Terra; soerguimentos de várias bordas
  não somam (vale o maior de cada sinal); teto suave 4,5 -> ~6,5 km e piso −7,5 -> ~−9 km. Resultado (seed padrão):
  terra 29 % (Terra 27 %), crosta continental 35 % (35 %), mediana de todas as células −3602 m (−3533), interior
  continental p50 271 m (259), p95 1556 (1718), p99 2500 (4456: falta um "Tibete"), oceano interior p50 −4404 (−4592).
  Água "Natural" agora = ~27 % de terra (antes ~46 %); bias −1/−0,5/+0,5/+1 = 78/47/12/3 %. Custo 38 µs/ponto
  (antes 18). `settings.GENERATOR` = "p6.2" (blocos antigos são descartados). Não visto no jogo.

- P6.2 placas em dois níveis + CPU do servidor (antes chamado de "P7" aqui; a P7 do plano é hidrologia e água): **só offline** (08/12/2026). `tectonics.py`: células finas F =
  min(P, max(P/4, 800 km)) (Voronoi em grade com jitter) agregadas em placas grandes P por diagrama de potência
  (peso 1,4·P·u², janela 5×5); microplaca = célula fina perto da borda (`MICRO` 0,15); crosta por célula fina (campo
  suave + acaso, corte pelo quantil de `p_cont`), então costas dentro de uma placa são margens passivas. Campo perto:
  as 3 células finas mais próximas (janela 5×5 exata), pesos que zeram antes da troca (subtrai o 4º), arestas Voronoi
  exatas por célula (`_neighbours`, 10 slots, `adj` em cone na ponta da aresta); misturas para alvo (fossa, antearco) sem
  ordem (1 − Π(1 − a) para a média ponderada). Campo longe (`_far`): arestas exatas do diagrama de potência por placa
  grande (`_plate_edges`, 20 slots, 48 candidatos), idade = mistura das 3 placas de menor potência (mesmo truque do 4º).
  Talude/sopé continental pela mistura de crosta 3× mais larga (`MARGIN`). Sem descontinuidades (teste `Continuity`:
  passos de 10 m < 25 m). Gradiente entre células de 8,34 km (média sqrt), m/km p99/p99,9: Terra 107/202, P5000 82/150,
  P1200 109/178, P300 150/257. Calibração v12 (P = 5000, `ours --tag v12 --plate-km 5000 --span-km 40000 --stride 3`,
  ~4 min): tamanho de placa (√área) p5/10/25/50/75/90 1571/3166/5530/8419/9303/12451 (Terra 2215/3526/6467/7445/7647/
  10227); terra 29 % (27), crosta continental 35 % (35); interior continental p50/75/90/95/99 225/516/928/1725/3948
  (259/561/1165/1718/4456); colisão pico 900 m (1196); cordilheira de subducção a 300 km 530 (381); transformante
  oceânica a 5 km −3572 (−3333); dorsal, arco de ilhas e idade-profundidade batem. Desvios: oceano interior p90 −4145
  (−3233: faltam platôs/fundo jovem), todas as células p99 3608 (2746: platôs altos demais). Água −1/−0,5/0/+0,5/+1 =
  80/54/29/16/6 % de terra; bias 0 dá 24–29 % de P300 a P5000. Custo ~45 µs/ponto. Slider "Plate size" 300–8000 km,
  padrão 5000 (como a Terra; mundos salvos mantêm o valor). `GENERATOR` = "p7.0", servidor 0.9.0 (API 5).
  CPU: medido com 96 tiles do mapa sobre a árvore de processos (o python.exe do venv é um lançador; o servidor roda
  num processo filho): antes 62–73 threads, prioridade normal, 0,10 núcleo médio, p95 0,29; agora 14–19
  threads, abaixo do normal, 0,10 / 0,24; ocioso 0 nos dois. Desconexão do cliente não loga mais traceback.
  Fila da GPU: jobs têm `wanted_until`; os do mapa expiram em 30 s (`MAP_JOB_TTL`) e fechar o mapa manda
  `POST /map/cancel` (tira da fila os jobs do mapa que ninguém mais pediu). Servidor 0.9.2.
- Sub-placas (08/12/2026, **só offline**): F = min(P, `sub_plate_km`) (slider "Sub-plate size" 25–2000 km, padrão
  1250; "Plate size" agora 100–8000). Abaixo de `BELT_ROOM_KM` (870 km da Terra) as larguras das bordas e a curva
  idade-profundidade encolhem por g = F/870 (piso `BELT_MIN` 0,5); colisão × g^0,25; mistura entre células ≥ 10 km;
  ruído da costa ≥ 40 km da Terra. P5000/F1250 = idêntico ao p7.0 (0,0 m), então a calibração v12 vale.
  Gradiente entre células grossas (m por km da Terra, p99/p99,9): Terra 107/202, P5000 53/129, P1500/F300 141/312,
  P200/F200 213/331, P200/F50 276/397 (mais costas por área: mais íngreme que a Terra mesmo sem encolher as bordas,
  252/370). `GENERATOR` = "p7.1". Testes 11/11 (o `Continuity` inclui 200/50).
- Rugosidade pela tectônica + ruído da elevação (08/12/2026, **só offline**, ver abaixo o que rodou com o modelo):
  o canal 1 do mapa grosso é p5 (sqrt): treino = média − quantil 5 % da elevação sqrt da célula (ETOPO 30", 9 px; o
  modelo base recebe média e p5 de 4×4 células grossas por tile latente). Nós não o condicionamos: o modelo grosso o
  inventa só pela elevação. `sp2td/relief.py`: no `_coarse_inference`, rugosidade do modelo (canal 0 − canal 1) ×
  exp(força × log_ratio), com log_ratio de `sp2td/relief_table.json` (gerado por `earth_calibration.py relief`: ETOPO
  60" em células 4×~4 px, |lat| ≤ 60, PB2002; razão entre a mediana por tipo de borda × distância × elevação e a
  mediana só por elevação; amortecido por n/(n+400), limitado a ×0,25..×4). Na Terra: terra de 150–800 m a até 200 km
  de subducção ~4× (teto), junto a colisões 2–4×, interiores a mais de 800 km ~0,8×. Classificação nossa pelo
  `plates_view` (mesmas categorias do `run_ours`, distância em km da Terra ÷ g). Custo ~0,08 s por tile grosso 64².
  A rugosidade média a 60" é 0,95 (sqrt m), contra 1,14 do treino do modelo de 30 m (`world_pipeline_config.json`):
  por isso usamos razão, não valor absoluto. `cond_snr` do export de 30 m = 0,5 nos 5 canais (não 0,3 do código);
  o 1º agora vem do mundo. Opções `[Generator] ReliefFromTectonics` (0–2, padrão 1) e `ElevationConditioningNoise`
  (0,02–2, padrão 0,5) vão no `/world/open` (`reliefStrength`, `elevationCondNoise`) e na chave de geração do
  cliente (`ReservedZones.GenerationKey`). `GENERATOR` = "p7.2". Testes 14/14 (`ReliefFromSetting`).
  `tools/preview_layout.py` ganhou `--relief`, `--elev-noise`, `--at-km X Z`, e imprime declive da grade baixa.
  Com o modelo (ORT-DML, sem o jogo): P200/F50, seed 1627423718, 9×9 blocos em (56, −312) km (terra perto de
  colisão/subducção, escolhida por contraste): declive da terra a 240 m p50/p90/p99 60/176/294 m/km (força 0) ->
  140/401/667 (força 1); por fator: 2,5–4× (62 % dos px) 64/180 -> 161/423, 1,5–2,5× 48/163 -> 84/336, < 1× quase igual.
  Visual: vales e cristas no lugar de colinas lisas, costa ativa recortada (ilhas, rias); planície interior lisa.
  `ElevationConditioningNoise` não foi comparado com o modelo.
- Clima pela geografia (09/12/2026, **só offline**): `sp2td/climate.py`. Os 4 canais de clima do modelo (temperatura ao
  nível do mar, sazonalidade bio4, chuva bio12, CV da chuva bio15) seguem a distância à costa e o "fetch" (terra que o
  vento cruzou até ali), pela tabela `sp2td/climate_table.json` (`earth_calibration.py climate`: WorldClim 2.1 10' do
  clone em `third_party/terrain-diffusion/data/global`, terra a |lat| ≤ 60, desvio mediano em relação à mediana da
  faixa de 5°, células sem serra > 800 m a barlavento; Terra: chuva ×1,78 na costa com fetch curto, ×0,74 a > 1000 km
  da costa com fetch longo; sazonalidade ×0,56 a ×1,09; CV ×0,73 na costa). Geografia numa grade a cada 4 células
  grossas (~31 km) da elevação de condicionamento (tectônica + lago), em chunks 32² com cache LRU; margens cobrem a
  maior distância usada (costa 1380, fetch 3580 km da Terra), então tiles vizinhos batem (teste). Temperatura e chuva
  mexidas no raw (antes do finalize: lapse e sazonalidade seguem), sazonalidade e CV no final. Zonas de latitude
  opcionais: latitude virtual 0..60..0 (onda triangular em Z, `climateZonesKm` = equador até 60°, `startLatitudeDeg`
  na origem); o ruído vira mediana + u × IQR da faixa (u = ruído normalizado pela distribuição global do raw); vento
  de leste abaixo de 30°, de oeste acima (mistura 25–35°, também na chuva orográfica). Mapa: o contorno (L9+) usa a
  mesma geografia/zonas. Custo: 1º tile ~1,8 s a mais, vizinho ~0,2 s, quente 4 ms. Opções do mundo "Climate from the
  land" (0–2, padrão 1), "Latitude zones" (Off/500–20000 km, padrão Off), "Latitude at the start" (0–60, padrão 40).
  `GENERATOR` = "p7.3", servidor 0.9.3. Testes 19/19 (`ClimateFromGeography`).
- Falha da GPU no jogo (09/12/2026): no 1º voo com o clima novo a GPU passou a devolver lixo (grades baixas de
  −12 000..+14 000 km, vistas como "raios" na tela) e 30 s depois o driver resetou (evento 4101). Não era a entrada:
  as mesmas grades refeitas fora do jogo saem normais e a (5,0) bate bit a bit com a do jogo. Jogo a 9 FPS, Armor
  Fragments também usa a GPU (OpenCL). O lixo ficou no cache do pipeline (latentes) e em disco (8 `l_*.f32`, apagados).
  Servidor 0.9.4: `implausible()` (não finito ou |h| > 16 km × exagero) em blocos, grades baixas e unidades do mapa;
  `_checked` recarrega as redes e refaz o pipeline (descarta o cache) e tenta de novo uma vez; nada inválido é gravado.
  Log: `[GPU] ... the GPU returned heights ...`. Teste `GpuGarbageGuard` (20/20).
  2º reset às 10:56:21 (servidor 0.9.4, mapa aberto): o erro do DirectML vem no código de página do Windows em
  português e o ORT falha ao decodificar (UnicodeDecodeError), então não era reconhecido como perda do dispositivo e
  o servidor falhou 54 pedidos seguidos. Servidor 0.9.5: `OrtNet._run` decodifica com `mbcs` e marca qualquer falha do
  `session.run` com `RUN_FAILED` (em `DEVICE_LOST_MARKERS`) -> recarrega as redes. Teste `DeviceLostText` (21/21).
  Medido (sem o jogo): o maior `session.run` dura 0,29 s (decoder 512 px; base em lote 4: 94 ms; lote 1: 39 ms),
  longe dos 2 s do TDR, então os resets não vêm de despachos longos nossos. Usuário: GPU a 2600 MHz e potência 94 %
  (sem undervolt); resets frequentes durante a geração, com o jogo e o Armor Fragments (OpenCL) na mesma GPU.

- Geologia + relevo de rocha (09/12/2026, **só offline + servidor com o modelo, nada no jogo**). Dados: GLiM
  (Hartmann & Moosdorf 2012, CC-BY 3.0, polígonos em Eckert IV) rasterizado a 1 km em
  `server/data/earth/glim/glim_1km.npz` (fora do git). A tabela `sp2td/geology_table.json` sai de `earth_calibration.py
  geology`: fração de 13 classes por borda de placa × distância × elevação (como o relief), correção pela chuva (bio12),
  log-razão de rugosidade por classe e a curva "mesma classe a d km". `sp2td/fastnoise.py`: hash/value/fBm/Worley/unidades
  em numba (`njit(cache, nogil)`, idêntico bit a bit ao `noise.py`, fBm 18× mais rápido; fallback NumPy).
  `sp2td/geology.py`:
  - unidades aninhadas (Voronoi com warp, `LEVEL_KM` 480..0,5); a classe é sorteada por unidade (Gumbel) e mantida
    pela filha com `KEEP`. Curva "mesma classe" a 1–300 km bate com a Terra (0,92 vs 0,93 a 1 km; 0,30 vs 0,37 a 300 km);
  - `su` (sedimentos soltos) é cobertura: em declive > 18° aparece a rocha de baixo;
  - o mapa omite unidades < 4 px; com células grossas no pixel usa `fields_on_grid`.
  - `rock_relief` nos blocos (bloco pedido com `PAD` 8 amostras a mais, `Layout.block_pad`): exposição pelo declive,
    camadas em degraus sobre dobras (`FOLD_M`), diáclases (Worley em 2 orientações fixas), costelas da foliação, ravinas.
    Média ~0, escalas fixas. Opção do mundo "Rock detail" (`rockRelief` 0–2, padrão 1, na chave de geração).
  - No `relief_coarse` o fator da rocha soma ao da borda (log), limitado a ×0,2..×5.
  - Camada do mapa `geology` (cores = `GeologyColours` do `MapOverlay`); `/map/probe` dá `rock`.
  - `GENERATOR` = "p7.4"; testes 27/27 (`GeologyAndRock`).

  Com o modelo (ORT-DML, sem o jogo, mundo do usuário P500/F100 com o lago vanilla):
  - blocos vizinhos batem nas bordas (≤ 5 mm);
  - o relevo de rocha custa ~1 s de CPU por bloco (1º ~5 s: JIT + chunks);
  - bloco frio ~15 s com 1 s de acabamento;
  - visual: degraus e diáclases nas encostas, planícies iguais.

  Unidades a 30 m ficam a cada 2 amostras (`CLASS_STRIDE`). Não visto no jogo: o slider, a camada Geology, a legenda,
  a leitura `rock:` sob o cursor e o relevo de rocha no voo.
- Crest para a P7: estudo em `plugin/CREST.md` (lago elevado = `LevelLodInput`; a flutuação já consulta o Crest;
  exige "Rivers and waves" ligada; plano do teste em jogo). A P7 usou o modo Texture (um input por bloco), não Geometry.

- P7 hidrologia e água (09/12/2026; **a escavação dos blocos foi trocada pela P8, abaixo**): **servidor testado offline e com o modelo (sem o jogo); plugin só compilado** (DLL
  copiada para o SP2_ALT, nada visto no jogo). Opção do mundo "Rivers and lakes" (`hydrology`, padrão ligada, entra na
  chave de geração; desligada = sem escavação e o mar inunda toda bacia abaixo de 0). Servidor 0.10.1, API 6,
  `GENERATOR` = "p7.6".
  - Mapa grosso (`hydrology.py`; tiles de 48² células com 48 de margem, função só do mundo, `[HYDRO] tile`):
    - evaporação potencial de Thornthwaite; escoamento pela curva de Budyko (forma de Fu, w pela rocha);
    - rotas D8 por priority-flood sobre o p5;
    - depressão vira lago no transbordo se a entrada cobre a evaporação (aberto); senão, nível de equilíbrio (fechado,
      salgado), ou salina se < 4 km²;
    - vazão acumulada, rio a partir de 2 m³/s; intermitente pela variabilidade da chuva e pela rocha; em calcário e
      evaporitos rios < 15 m³/s somem (carste);
    - área abaixo do mar < 20 000 km² sem ligação = bacia interior (não é mar).
  - Blocos (`rivers.py`, ~0,2 s de CPU por bloco):
    - as ligações grossas viram portões nas bordas das células;
    - nível do portão = fundo do terreno fino − 1 m (os valores grossos erram o fundo do vale por 40 m p50, 150 m p90);
    - portão numa borda de bloco: o 1º bloco grava em `gates.txt` e o vizinho lê; rio reto por S px dos dois lados;
    - dentro da célula, priority-flood pela altura (+3 m de ruído) dá a árvore; nível = chão − 1 m, nunca subindo rio
      abaixo, soleira cortada até `CUT_MAX` 120 m (mais fundo, o rio some antes e volta como nascente depois);
    - saída interna acima da água que chega é rebaixada; saída na borda do bloco fica, e a água represa (lagoa) ou some;
    - canal parabólico (Leopold & Maddock); paredes a 29°, ou 19° onde o corte é fundo (vale, não canal); diques ≤ 3 m;
      lagos pela pertença às células, fundo ≥ 0,5 m, borda +2 m; salina plana no nível.
  - Medido em 16 blocos (P500/F100, lago vanilla):
    - cortes p50/p99/máx 13/164/199 m; antes das correções havia degraus de canal nas bordas e aquedutos de até 414 m;
    - terreno levantado > 5 m só 0,1 km² (borda de lago); 0–3 sumidouros por bloco;
    - emendas: alturas ≤ 0,1 mm, água 0;
    - bloco frio com o 1º tile de hidrologia ~32 s, vizinhos 2–4 s;
    - testes 39/39 (`test_hydrology.py` 12: emendas e ordem, rio nunca sobe, mesma seed = mesmos rios, tiles vizinhos).
  - Mapa: camada "Water" (escoamento + rios, intermitentes, carste, lagos, lagos salgados, salinas; legenda); rios e
    lagos também no "Satellite"; `/map/probe` devolve `water` (escoamento, chuva, PET, vazão, lago e nível).
    `/water?world&bi&bj` = níveis do bloco (204 = só o mar).
  - Plugin `Water/`:
    - `CrestWater`: `LevelLodInput` em modo Texture por reflection (`_Mode`, `_Data`, `_Input`; no `CompatibilityCheck`);
    - `WaterStreamer`: um input por bloco a menos de `[Water] RadiusKm` (12) da câmera, textura 513² float32 de
      `blocks\v_bi_bj.f32`; sai a `RadiusKm + KeepKm`; nada perto das ilhas vanilla;
    - `TestLakeWater`: lago de teste numa mesa da ilha de teste.
    - Config `[Water]` Enabled, RadiusKm, KeepKm, Blend (Off), Queue (−100), UploadsPerFrame, LogSeconds;
      `[Test terrain]` Force (ilha de teste mesmo com spawn), Lake, LakeLevel 300, LakeRadius 600, LakeWestKm 1,6.
    - Exige "Rivers and waves" ligada (senão avisa). Bacia abaixo do mar em terra recebe nível h − 2 (o mar do Crest
      não aparece), só dentro do raio.
  - Não feito:
    - água longe: além do raio, lago elevado fica buraco seco e bacia abaixo do mar mostra o mar;
    - correnteza (`FlowLodInput`) e espuma;
    - respingo, som e IA no nível do lago (usam o mar global);
    - calibração com HydroRIVERS/HydroLAKES (pede download).
  - Logs esperados:
    - `[WATER] Crest: ...`, `[WATER] raised water within 12 km ...`, `[WATER] block (bi,bj): water levels a..b`,
      `[WATER] inputs n (...)`, `[WATER] test lake: ...`;
    - aviso `[WATER] the game's "Rivers and waves" water setting is off ...`;
    - no servidor `[HYDRO] tile (u,v) ...` e `[GEN] block ... water: n river tree(s) ...`.
  - Teste no jogo:
    1. `[Test terrain] Force=true`, voo procedural, hidroavião no lago de teste (+300 m, 1,6 km a oeste do spawn):
       boia? a rampa da borda fica sob a margem?
    2. mundo com rios: tecla M, camada Water, achar um lago elevado perto e pousar;
    3. repetir com "Rivers and waves" desligada (deve avisar).

- P8 hidrologia por regiões, "o terreno decide" (10/12/2026): **servidor testado offline e com o modelo (sem o jogo);
  plugin só compilado** (DLL no SP2_ALT, nada visto no jogo). Motivo: no jogo a P7 tinha água na altura errada, rios
  artificiais e rios cortando o terreno. Servidor 0.11.0, API 7, `GENERATOR` = "p8.0" (blocos antigos são refeitos).
  - Região (`drainage.py`): 8×8 blocos = 512² células de 240 m, sobre a grade baixa dos latentes (4×4 tiles de chão de
    256 células). Priority-flood, incisão das saídas, lagos, lagos terminais; bordas resolvidas sozinhas antes
    (`solve_edge`), então as regiões vizinhas batem em qualquer ordem. O mapa grosso só dá escoamento e grandes rios.
  - Bloco (`valleys.py`, ~0,4 s de CPU):
    - o chão de 30 m escolhe o curso entre os portões; rios só chegam a < 4 px da borda nos portões;
    - leito com a amostra vizinha 0,15 m sob a água (`SHOAL`): com leito de 1 amostra, 25 % da fita ficava coberta;
    - cabos e ilhas do próprio bloco nas margens dos lagos (`SHORE`);
    - rios ≥ 90 m (`CREST_WIDTH`) são água do Crest; os mais estreitos vão só em `r_bi_bj.bin` (int32 n de linhas; por
      linha int32 n e n × (linha px, coluna px, nível m, largura m) float32, rio abaixo).
  - Chuva corrigida por temperatura com o WorldClim (`ClimateTable.rain_on_earth`, sem zonas de latitude).
  - Medido: 100 blocos salvos em 2 áreas e 21 blocos novos com o modelo, no mundo do usuário:
    - emendas ≤ 2 mm, 0 subidas reais de nível (máx. 1e-5 m), nenhum ponto da fita coberto, testes 43/43;
    - **1º bloco de um mundo novo ~95 s** (25 blocos em ~185 s): ~25 s do mapa grosso + 16 tiles de chão a 4 s; região
      vizinha ~10–30 s a mais, pedida antes (`_prefetch_regions`, a 2 blocos).
  - Mapa: rios e lagos do plano até o nível 3 (pede as regiões); acima, só os grandes rios do mapa grosso.
  - Plugin:
    - `Water/RiverStreamer`: fitas dos rios < 90 m, sem física, por quadrante de bloco, visíveis só com o tile L0 do
      mesmo lugar; sobem `LiftPerKm` com a distância. Config `[Rivers]`.
    - `[Water] PreciseHeights`: ondas do Crest em `Precision` (o nível segue). Em meia precisão o nível erra até 0,5 m a
      1–2 km de altitude e 1 m a 2–4 km: causa provável de parte da água errada. Troca desligando e ligando os LODs
      (`CrestWater.SetMode`), porque o Crest alterna 2 texturas e só recriaria uma.
    - `CompatibilityCheck.Property` procura nas classes base (o aviso de `WaterRenderer.Instance` era falso).
  - Defeitos conhecidos: alguns trechos retos perto das bordas de bloco, fundos de vale planos onde houve aterro, cortes
    de até ~600 m em serras muito altas (p99 ~220 m).
  - Não feito: lagos além de `[Water] RadiusKm`, correnteza e espuma, boiar em rios estreitos.
  - Logs: `[RIVERS] rivers under 90 m ...`, `[RIVERS] n river(s), ...`, `[WATER] Crest's water heights set to 32-bit ...`;
    servidor `[REGION] (u,v) of ...`.
  - Teste no jogo: ver no log se o COMPAT não falta nada; pousar num lago alto (nível na margem? treme?); voar baixo
    sobre um rio estreito (contínuo? cor? reflexo?); subir e ver a fita sumir com o tile L0; FPS com `[Rivers] Enabled`
    ligado e desligado.

- P8.1 rios estreitos no Crest, menu do mapa com teleporte, servidor mais rápido (10/12/2026): **servidor testado offline
  só na CPU (43/43 testes; nada com o modelo depois da mudança); plugin só compilado** (DLL no SP2_ALT). Motivo: no jogo as
  fitas flutuavam e não tinham a água do Crest. Servidor 0.12.0, API 8, `GENERATOR` = "p8.1" (blocos antigos são refeitos).
  - Leito (`valleys._profile`): a altura da 1ª amostra de margem é escolhida para o plano da água cortar a margem na largura
    real (o chão entre duas amostras de 30 m é uma reta). `_line_dist` = distância e nível na linha do rio; `_corners` = passos
    NO-SE, onde a Unity dobra o quadrado de SO a NE e as duas margens fariam uma barragem; `_wide_beds` = leitos > 2 amostras.
    Medido em 100 blocos salvos: largura vista p50 10/12/21/43 m para 5/8/16/35 m reais (antes 28/30/40/46); meio do rio
    seco 0,25–0,43 % dos pontos (antes 3,9 %); emendas ≤ 2 mm.
  - `blocks/w_bi_bj.f32` = níveis com todos os rios (só em blocos com rio < 90 m); `v_` continua sem eles (mapa, longe).
  - Plugin: `WaterStreamer` faz 4 inputs por bloco a partir do `w_` (257², queue + 1, Blend Off), cada um ligado só com o tile
    L0 do lugar. `RiverStreamer` (fitas) só com "Rivers and waves" ou `[Water] Enabled` desligado; saiu `[Rivers] MaxWidth`.
    `CrestWater` põe também o `DepthLod` em Precision (rios têm decímetros de fundo).
  - Mapa: botão direito abre menu (`MapOverlay.OpenMenu`, `MapMenuSheet`): teleportar ao chão (ou à água), teleportar no ar,
    centralizar. `WorldMap/Teleport.cs`: pede os blocos a 1,5 km (no ar só `/lowres`), `Streamer.BuildAround` monta os tiles,
    `WaterStreamer.Focus` prepara a água, depois `PositionUtility.TeleportPlayer`. Continua com o mapa fechado. Sobre as ilhas
    vanilla só no ar.
  - Velocidade: janela grossa nova ~26 s -> ~5 s de CPU (cache por célula em `Layout`, numba em tudo); região pede 768² células
    do chão de 240 m em vez de 1024² (tiles de 128²). Medido na RX 7600: base em lote 4 = 54 ms fp32 / 35 ms fp16, decoder
    152 / 117 ms. fp16 ainda não adotado (falta conferir planícies a 30 m); int8 não medido. Tempo total de um mundo novo
    depois disso: não medido.
  - Logs: `[RIVERS] first narrow rivers in the game's water ...`, `narrow rivers in n tile(s)` na linha `[WATER] inputs`,
    `[RIVERS] ribbons on/off`, `[MAP] teleport ...`, `[STREAM] n tiles built around ...`.
  - Teste no jogo: voar baixo sobre rio estreito (água do Crest? encosta nas margens? ondas calmas?), pousar hidroavião num
    rio de ~80 m, FPS com `[Rivers] Enabled` ligado/desligado; mapa: botão direito em terra, lago, mar e área nunca gerada.
- P8.2 CPU do servidor, acabamento paralelo e fp16 (10/12/2026): **servidor medido com o modelo, sem o jogo; plugin só
  compilado**. Servidor 0.13.0 (API 8); blocos fp32 não mudam (mesma `GENERATOR`, arquivos idênticos bit a bit).
  - `server.py`: a thread da GPU faz só a metade de GPU de um job (`_run` devolve a metade de CPU); `_finisher` (
    `--finish-jobs`, `[Server] FinishJobs` 2) faz relevo de rocha, rios, arquivos e planos de região, numa fila por
    prioridade; `FINISH_AHEAD` limita a espera; `done_lock` antes de `cond`.
  - `OrtNet._wait_asleep`: o `session.run` do DirectML gira um núcleo a 100 % esperando a GPU (a opção
    `ep.dml.enable_cpu_sync_spinning` não muda nada); com a saída presa na GPU dorme `GPU_SLEEP` do tempo esperado: ~2 %.
  - 25 blocos numa área nova (fp16): 131–139 s -> 72–76 s; CPU do processo 89 -> 39 s.
  - `[Server] Precision` (fp16 padrão desde 10/12/2026, ok do usuário | fp32), entra na chave do mundo só quando fp16 (troca =
    blocos refeitos; mundos salvos em fp32 são gerados de novo). A rede
    grossa fica em fp32.
  - Comparação a 30 m, 184×184 km, contra fp32: fp16 |dH| p50/p99 2,3/46 m, planície 0,2/10 m, mesma rugosidade; int8
    4,0/38 m com textura diagonal fina em encostas lisas; fp8 parecido. Tempo por chamada base/decoder: fp32 55/153 ms, fp16
    36/118, int8 com convolução inteira (`QLinearConv`) 102/296. O QDQ (82/186) não rodava convolução inteira: sem
    `QuantizeLinear` na saída o ORT mantém `Conv` float e descompacta os pesos a cada chamada. int8/fp8 descartados (mais
    lentos; RDNA3 não tem fp8).
  - Potência (144 blocos): fp32 81 J/bloco e 336 W de pico; fp16 49 J/bloco e 193 W. Mas no servidor completo o fp16 ainda
    teve 5–8 picos >= 215 W (máx. 310), sempre nos tiles de chão (rajadas curtas da rede base): reduz, não elimina.
    Encher as pausas não reduziu os saltos no servidor real. Limite por software: clock máximo pelo driver (ADL
    Overdrive 8, 255–3000 MHz), não aplicado: só com ok do usuário.
- P8.3 rede de detalhe e TerrainSR como opções do mundo (10/12/2026): **servidor testado com o modelo (sem o jogo, 55/55 testes);
  plugin só compilado** (DLL no SP2_ALT; a seleção e as costuras do `Streamer` conferidas fora do jogo com blocos reais).
  Servidor 0.14.0, API 9, `GENERATOR` igual (mundos salvos não são refeitos).
  - Menu, seção "Ground detail": "Detail network" (Diffusion decoder | Autoencoder; `WorldDefinition.Autoencoder`, entra na chave:
    troca refaz os blocos) e "TerrainSR (7.5 m ground)" (`FineGround`, fora da chave: liga e desliga sem refazer). Padrão: decoder, SR
    desligado. Juntos podem mostrar linhas retas fracas em planícies (aviso no menu).
  - Arquivos opcionais em `server/.cache/models/{autoencoder,terrainsr}` (`models.EXTRAS`, sha256; `setup.ps1 -Extras download`).
  - `sp2td/autoencoder.py`: decoder do autoencoder do próprio Terrain Diffusion (MIT) no lugar do `decoder_model`; ONNX exportado
    uma vez (`.cache/onnx/autoencoder-*`). 66 ms por chamada contra 125 (fp16). Mediana 2–8 m do decoder atual, 10–34 % menos
    textura abaixo de ~100 m.
  - `sp2td/terrainsr.py` (Apache 2.0, LICENSE e NOTICE junto dos arquivos): amostras de 30 m tratadas como células de 100 m com alturas
    × 100/espaçamento. Unidade (u,v) = 128 px nativos (3,84 km), 513² a 7,5 m, `blocks/f_u_v.f32`, pixel inicial (u*128-256, v*128-256);
    `GET /fine?world&u&v` gera os blocos que faltarem. Cada célula de 30 m mantém a média; a menos de 2 px da água é exatamente a
    malha de 30 m (`mesh`, diagonal SO–NE), detalhe inteiro a 7 px; bordas iguais às do vizinho já gravado (`lean`, ≤ 8 cm).
    0,4–0,7 s por unidade; `/pregen` com `fineKm` faz as do início.
  - Plugin: `Ground/FineStore.cs`; `Streamer` com os níveis −1 (3,84 km, 15 m) e −2 (1,92 km, 7,5 m), com colisão. Bordas dos nós em
    quartos de px nativo. Um tile de 30 m só se divide com as 4 unidades na memória e nunca sob uma aeronave a menos de
    `[Streaming] FineHoldHeight` (60 m) do chão. Distâncias: `[Streaming] FineDistancesKm` "3,1.2" (a altura sobre o chão conta).
    `StreamField` usa o chão fino quando carregado; o teleporte espera por ele até 30 s.
  - **Defeito antigo corrigido em `StitchSide`** (todos os níveis): entre dois vértices do tile grosso a borda ia em direção à altura 0
    (o 2º vértice só era lido se o 1º ponto não caísse num vértice). Erro de até ~1300 m na linha da borda; provável causa dos furos
    pontilhados nas costuras. Agora ≤ 1 mm, e até ~1 m no canto entre três níveis.
  - Logs: `[STREAM] TerrainSR: 15 m ground within ...`, `tiles 7.5 m n / 15 m n / L0 ...`, `[NET] fine ground (u,v) ...`; servidor
    `[FINE] TerrainSR loaded ...`, `[FINE] unit (u,v) ...`, `pipeline ready ... autoencoder decoder`.
  - Teste no jogo: costuras ao longe (sem furos?); ligar TerrainSR e comparar FPS e `hitches>16ms`; decolar e pousar (o chão não pode
    pular sob o avião); rio estreito com SR ligado; teleporte ao chão.
- P8.4 decoder no MIGraphX, opcional (10/12/2026): **servidor completo testado com o modelo, sem o jogo; plugin só compilado; o
  `setup.ps1 -Migraphx install` inteiro não rodou (só o seu `migraphx.prepare()`, com a compilação já pronta)**; 57/57 testes.
  - No Windows ML 2 o MIGraphX vem dentro do `AMDGPUExecutionProvider` (pacote do Windows Update, opção `profile=migraphx`); exige
    24H2+ e RDNA 3+. ONNX Runtime 1.30 da Microsoft em `server/.cache/winml` (a `.venv` não muda); o DirectML dela dá alturas idênticas
    bit a bit às da 1.24.
  - `sp2td/migraphx.py`, `[Server] Migraphx` (padrão false). Só o decoder fp16 de 512 px; sem `ready.json` desta versão do provider e da
    rede, ou depois de uma recuperação da GPU, fica no DirectML. O servidor nunca compila (~10 min, ~13 núcleos).
  - RX 7600, por chamada, DirectML fp16 / MIGraphX fp16 / MIGraphX int8: decoder 117 / 79 / 109 ms; base 33 / 37–40 / 44 ms. Lotes de 8 e
    16 não ajudam a base. Potência média igual (~158 W). Alturas antes dos rios: |dH| p50 2 cm, máx. 1,1 m.
  - Servidor, 9 blocos de um mundo novo, uma rodada de cada: 30,9 s contra 32,1 s do DirectML; energia 2,5 / 2,6 kJ; pico 213 / 252 W;
    quedas e saltos de potência iguais. Blocos finais: |dH| p50 5 cm, p99 24 cm, máx. 51 m, porque um rio estreito pode mudar de curso
    (8384 dos 8397 pontos > 1 m ficam junto a rios). A chave do mundo não inclui a opção: trocar no meio de um mundo pode deixar degraus
    de rio na borda. Mundos com o autoencoder não usam o MIGraphX.
  - **Defeito antigo corrigido** (`valleys.carve`): bloco com nascentes e nenhum rio desenhado (todas num lago) saía NaN em todo o
    interior. Nenhum dos 312 blocos salvos tinha isso. `_finish_block` agora recusa gravar alturas não finitas.
  - int8 real só com `ConvInteger`/`QLinearConv` (QDQ é descartado e roda em fp32): mais lento que fp16 e erro 4–8 %. Descartado.
  - Defeito do MIGraphX: `Einsum`-`Softmax`-`Einsum` (atenção da base) dá 50 % de erro; com `Transpose` + `MatMul` sai certo.
  - Busca exaustiva (`compute_mode=maximum`) da base: interrompida aos 42 min por um corte de energia; sem resultado.
- P9 rios planejados no chão de 30 m (10/12/2026): **só na CPU, com o modelo, sem o jogo; nada medido na GPU**. 59/59 testes. Servidor
  0.15.0 (API 9), `GENERATOR` = "p9.0" (todos os mundos são gerados de novo).
  - Causa dos diques e cortes: o plano usava o canal de 240 m dos latentes, borrado. O fundo real dos vales fica 10–57 m abaixo e sobra
    ±30 m de erro que fórmula nenhuma prevê (ajuste linear testado em 167 blocos).
  - `Server._ground_tile` agora decodifica o ladrilho (1024² px) e `drainage.cell_floor` guarda o fundo de cada célula, nunca abaixo do 2º
    lado mais baixo (crista entre dois vales não é passagem). Custo: ~256 passadas do decoder por região nova (estimado 17–30 s na RX 7600).
  - Corte das saídas das bacias mais fraco (`drainage.CUT*`: 15·Q^0,5 m; antes 60·Q^0,3): bacia funda com pouca água vira lago (2,6 % da região).
  - `valleys._natural`: cursos suavizados e com curvas (`BENDS`), até onde a encosta atravessada deixa (`BEND_M`), redesenhados amostra por
    amostra. `FILL_MOST` 1,5 m: o rio não é mais represado em 20 % da altura de uma elevação adiante.
  - Medido em 36 blocos (região −1,−1 do mundo do usuário), antes -> agora: água > 1 m acima das duas margens 6,8 -> 0,3 % da extensão;
    chão mudado > 1 m 4,8 -> 3,3 %; corte mais fundo 217 -> 94 m; emendas 0,4 mm. Retas de 12+ amostras 4,7 -> 3,6 %.
  - Sobra: fundos de vale aterrados e planos onde o rio passa por cima de uma baixada; rios em sulcos retos do próprio modelo seguem retos.
  - TerrainSR: o mapa de água nos canais de condicionamento funciona sem treino, mas o efeito é pequeno (margens +0,4 a +0,6 m). Ainda não
    ligado no servidor: junto da água `finish` mantém a malha de 30 m, então antes é preciso escavar o leito a 7,5 m.
  - Treino do decoder na RX 7600 (DirectML): gradiente igual ao da CPU, ~6 recortes de 128² por segundo, lote máximo 8.
- P10 rios redesenhados no chão de 7,5 m (10/12/2026): **servidor testado com o modelo (12 unidades na GPU, blocos prontos), sem o jogo;
  plugin só compilado** (DLL no SP2_ALT). 63/63 testes. Servidor 0.16.0, API 10, `GENERATOR` continua "p9.0". Só em mundos com TerrainSR
  (`FineGround`): sem ele, e além de ~3 km, vale o rio de 30 m.
  - `sp2td/fineriver.py`: `courses` (linhas do bloco -> curvas; meandros de ~11 larguras onde o declive é < 3 % e o chão ao lado é baixo, até
    2 px; pontas fixas na borda do bloco; afluente segue o rio principal), `without_rivers` (tira o leito de 30 m e alisa os degraus das
    paredes do vale antes da rede), `Field.carve` (leito, margem íngreme por fora da curva e praia por dentro), `levels` (água a cada 15 m).
  - Junto de lagos e mar o chão agora é a spline pelas amostras de 30 m, não mais a malha de triângulos.
  - Arquivos: `blocks/f_u_v.f32` = 513² a 7,5 m + 257² a 15 m (leitos largos o bastante para 15 m; tamanho antigo = refeito);
    `blocks/g_u_v.f32` = níveis 257² a cada 15 m, gravado antes do `f_` (sem arquivo = só o mar).
  - Plugin: `FineStore.PeekHalf` (tiles de 15 m), `WaterStreamer.SelectUnits/ShowUnits` (um input do Crest por unidade, queue + 2, ligado só
    com o chão de 15 m ou mais fino à vista).
  - Medido em 484 unidades sem a rede (36 blocos): meio do rio seco 0,03 % dos pontos a 7,5 m e 0,3 % a 15 m; água fora do leito 0,65 % da
    área dos rios (quase tudo < 0,4 m na própria margem); bordas entre unidades iguais. GPU: 0,65–0,85 s por unidade.
  - Largura mínima desenhada: 11 m a 7,5 m, 22 m a 15 m. Rio na emenda entre 15 e 30 m pode dar um salto de até ~60 m (longe).
  - Sobra: com "Rivers and waves" desligado as fitas do `RiverStreamer` seguem o curso de 30 m e não o leito novo.
  - Máscara de água nos canais do TerrainSR, desenhada pelas curvas: comparada em 4 unidades (CPU), diferença p95 <= 0,14 m junto da água e
    nenhuma à vista, porque o leito é escavado depois da rede. Fica desligada.
  - Logs: `[RIVERS] first water of the fine ground: unit ...`, `fine ones in n unit(s)` na linha `[WATER] inputs`.
  - Teste no jogo: mundo com TerrainSR, voar baixo sobre rio estreito e largo (curvas? água encosta nas margens? buraco seco?), ver a troca
    30 -> 15 -> 7,5 m ao se aproximar, pousar hidroavião num rio largo, FPS.
- P10.1 malha do TerrainSR e vala dos rios (10/12/2026): **servidor testado com o modelo, sem o jogo**; plugin igual. 64/64 testes. Servidor
  0.17.1, API 10, `GENERATOR` "p9.0". `blocks.FINE_VERSION` em `blocks/fine.txt`: trocar refaz só as unidades de 7,5 m, não os blocos.
  - A rede imprime quase o mesmo relevo em toda célula de 30 m, proporcional à inclinação (e um décimo disso com período de 15 m). `terrainsr.without_grid`
    subtrai a tabela `sp2td/terrainsr_grid.json` (feita por `tools/terrainsr_grid.py`) × inclinação e depois o que as células a ~3 de distância
    têm em comum. Inclinação da malha de 30 m em 10 unidades: 0,0102 -> 0,0004; 98,5 % do detalhe fica.
  - Trocar só a interpolação bicúbica por spline piora: a rede compensa parte da ondulação dela.
  - `fineriver.without_rivers`: o vale em V é alisado sem encher o fundo. Degrau a 10–25 m da água em rios com mais de 3 % de declive, p50/p99:
    3,1/6,9 -> 1,2/4,8 m. Sobra: 5–8 m nos rios de 16–18 % de declive; água fora do leito 0,56 -> 0,74 % da área dos rios, com uma mancha de
    até 3,5 m de fundo numa confluência íngreme (unidade −22,−30).
  - Testados abaixo de 7,5 m sobre esse chão (0,94 m, 6 trechos de 780 m), **não adotados**: ruído Phasor (22 e 7 m; 0,8 s de CPU por trecho;
    desvio 0,3–0,5 m em serra) parece riscado de perto, com pontos onde a direção é indefinida; NepalDTM-G (4 passos, 1,1 s de GPU por trecho)
    só afia quinas, desvio ~0,1 m, e 10 passos dão o mesmo. Phasor no lugar do TerrainSR perde o detalhe de planícies e colinas.
- P10.2 sulcos nas encostas dos vales (10/12/2026): **servidor testado com o modelo, sem o jogo; plugin só compilado** (DLL no SP2_ALT).
  65/65 testes. Servidor 0.18.0, API 11, `GENERATOR` "p9.0". Opção do mundo "Valley gullies" (`WorldDefinition.Gullies`, ligada por padrão, só
  aparece com TerrainSR ligado; fora da chave). Vai como `gullies` no `/world/open`; trocar refaz só as unidades de 7,5 m (`blocks/fine.txt`).
  - `sp2td/gullies.py`: ruído Phasor de 60 e 33 m, direção e declive do chão de 30 m suavizado, variação de profundidade, comprimento e
    direção por ruído. Só onde o TerrainSR deixou a encosta lisa (rms < 0,35..0,8 m por célula), some a 24 m da água e perto de lagos.
    A 15 m entra só o de 60 m.
  - Medido: até ~4 m, desvio 0,3–0,6 m onde entra; muda 6–20 % das unidades de vale e 0,5–1 % das outras. Água dos rios igual com e sem.
    Bordas entre unidades iguais (diferença antes do ajuste <= 2 cm). ~0,2 s de CPU por unidade.
  - Essas encostas lisas são quase todas paredes cortadas por `valleys.py` para o rio passar (2,6 % do terreno em 10 unidades).
  - Teste no jogo, New World 2: vales em X −111..−107, Z 96..100 km; X −119..−115, Z 104..108; X −142..−138, Z 92..96.
- P10.3 memória da placa (11/12/2026): **servidor testado com o modelo, sem o jogo; plugin só compilado** (DLL no SP2_ALT). 66/66 testes.
  Servidor 0.19.0, API 11, `GENERATOR` "p9.0" (mundos salvos continuam). Motivo: mundo novo levava mais de 20 min no jogo.
  - Com jogo, dwm, Opera e Discord na placa, o gerador (2,9 GB) passava do limite do Windows (7,19 de 7,96 GB) e o bloco único de 2 GB do decoder
    ia para a RAM: 18–99 s por pedaço de chão contra 1–3 s. Contador: placa 0,86 GB, RAM 2,56 GB (o normal na RAM é 0,57 GB).
  - O DirectML arredonda esse bloco para potência de 2, e o decoder passava pouco de 1 GB. `backend_onnx.plain_sums` troca as somas
    empilhadas e convertidas para fp32 por `Add`: 1 GB em vez de 2, 115 ms em vez de 134. Gerador 1,9 GB. Arquivos `*.fp16-sums.onnx`; o
    MIGraphX continua com o `fp16-export`. fp32 não mudou (2 GB).
  - 9 blocos de um mundo novo: 73 s (antes 83 s com a placa livre); pico 216 W contra 340. Blocos contra os de antes: |dH| p50 0,28 m, p99
    1,4 m, máx. 42 m (3 % dos pontos > 1 m; não verificado se são rios). Com a placa ocupada por outros 5 GB: 86 s; a rede antiga não fez nem
    1 dos 36 pedaços em 70 s.
  - O plano dos rios ainda exige 36 pedaços (184 km) antes do 1º bloco: ~60 s. Não dá para adiar a borda sem perder a emenda entre regiões.
  - `gpu.ProcessMemory` (PDH) a cada 5 s: RAM > placa = `slowMemory` em `/pregen` e `/health` e aviso `[GPU] the card's memory is full`. O menu
    mostra `planning rivers n/36` e `SLOW: graphics memory full`.
- P11 rios grandes inteiros, River size, camada Basins (11/12/2026): **servidor testado com o modelo em 2 mundos, sem o jogo; plugin só
  compilado** (DLL no SP2_ALT). Servidor 0.20.0, API 12, `GENERATOR` "p11.0" (todos os mundos são gerados de novo).
  - Defeito: nos limites entre regiões um rio de 1.403 m³/s virava 1, porque cada região achava a sua própria saída. 5 de 7 rios com mais de
    50 m³/s perdiam mais da metade da água.
  - Mapa grosso: as rotas usam a elevação **média** (antes p5, que atravessa serras estreitas). Contra a drenagem do chão de 240 m em 430×307 km:
    rios > 200 m³/s achados 42 -> 78 %, errados 33 -> 0 %. `MARGIN` = 2 tiles (bacias até ~740 km). Saída das depressões cortada por
    `CUT` (área de lago 19 -> 5,5 % da terra). Pedaço abaixo do mar na borda da janela só é mar a partir de `SEA_EDGE_KM2`.
  - `drainage.py`: `_coarse_steps` (passo diagonal no canto de 4 regiões = 2 travessias), `_open_border` (rio >= `BIG` 50 m³/s cruza o limite pelo
    vale mais baixo perto, mesmo contra a água local), `coarse_links` + `_lead` (da entrada até a saída certa, pelos vales: `_way`, Dijkstra
    com `UPHILL`; soleira cortada até `CLIMB`·√Q, máx. 300 m), `_agree` (a vazão na saída é a que a região vizinha recebeu; a diferença se espalha
    rio acima). `[REGION]` info: `strays` = rios que não foram, `unmatched`.
  - Sobra: onde o mapa grosso e o chão discordam (1 rio por região, em média), o rio cresce ou encolhe ao longo do curso. Trincheiras de
    até ~240 m por dezenas de km onde um vale baixo só sai cortando uma planície mais alta.
  - "River size" (`riverSize` 0,5–3, padrão 1, na chave): largura × tamanho; `block_plan` multiplica a vazão por tamanho², então leito, margens e
    meandros seguem. Portões ficam longe dos cantos conforme a largura.
  - Camada "Basins" (`maptiles.basins_image`): `basin`/`basinKm2` nos tiles `h_`; até o nível 3 pelos planos (`_plan_ends` segue pelas regiões
    vizinhas), até o 7 pelos tiles de hidrologia; `basin_end` segue de tile em tile; bacias pequenas em bege; `/map/probe` dá `basin`.
    Bacias maiores que a janela podem ter uma divisa reta falsa.
  - Medido: 1º bloco de um mundo novo 93 s (antes ~70 s); mapa grosso do 1º tile 11 s. Emendas: alturas <= 0,2 mm, água 1 amostra de 15 mil.
  - Teste no jogo: tecla M, Basins e Water; teleportar a um rio de mais de 500 m³/s; o rio segue inteiro? a trincheira incomoda? River size 2.
- P12 correnteza, espuma, ilhas e poços (11/12/2026): **servidor testado na CPU com blocos e rede reais; plugin só compilado** (o cálculo
  `RiverCurrent.cs` rodou fora do jogo com rios reais). Servidor 0.21.0, API 12, `GENERATOR` "p11.0" (blocos continuam), `FINE_VERSION` "5" (só o
  chão de 7,5 m é refeito).
  - Fonte: Peytavie et al. 2019, "Procedural Riverscapes" (tipos de Rosgen). Não usados: nickmcd (partículas sorteadas, sem emenda) e
    filthynobleman/river-generator (um rio aleatório num plano; sem licença).
  - `fineriver.courses`: 12 colunas por ponto. Fundo `POOL`/`RIFFLE` pela mesma fase dos meandros (fundo nas curvas, raso entre elas), largura
    variável, queda da água concentrada nos rasos (`_steps`), fundo mais cavado por fora da curva (`SCOUR`), ilhas (`_islands`: rios de 70 m ou
    mais com declive até 0,6 %; duas fileiras a partir de 140 m). `Field.shore` = distância à margem sem as ilhas. Nas bordas dos blocos tudo volta ao original.
  - Só com TerrainSR. Sem ele o rio de 30 m não muda.
  - Medido em ~50 unidades: leito seco 0,03 %, água fora do leito 0,04 % da área; emendas 0,0; 0,6–1,0 s de CPU por unidade.
  - `blocks/c_u_v.bin` = curvas da unidade em px a partir da sua 1ª amostra (formato de `pack_lines`, com 16 px de folga).
  - Plugin `Water/RiverCurrent.cs` (só números: velocidade de Manning pela largura e declive, espuma pelo declive com ruído) e `FlowStreamer.cs`
    (`FlowLodInput` RGHalf e `FoamLodInput` RHalf, um por quadrante de 30 m a partir do `r_` e um por unidade a partir do `c_`; ligados com o chão).
    Mundos já gerados têm correnteza sem refazer nada. Config `[Current]`.
  - Crest: `FlowTexture` pede `NegativeValues`; `FoamTexture` multiplica pelo passo de tempo (nomes conferidos em `resources.assets`), então a espuma
    estabiliza em força ÷ `FoamFadeRate`. Nada no jogo usa a correnteza para empurrar peças.
  - Medido fora do jogo: 99,4 % dos pontos correm rio abaixo; 0,45–3,4 m/s; 2–16 ms por quadrado em worker; espuma em ~7 % dos rios.
  - Logs: `[CURRENT] current x1, foam x1.5; Crest's flow on (...)`, `[CURRENT] first river current: ...`, `[CURRENT] current in n square(s) ...`.
  - Teste no jogo: voar baixo num rio: as ondulações descem? há espuma nos trechos íngremes? demais ou de menos (`[Current] Foam`)? FPS com
    `[Current] Enabled` ligado/desligado; com TerrainSR, ilhas e cor do fundo num rio de 100 m ou mais.
- P13 chão de 1,9 m em volta dos rios (11/12/2026): **só plugin, só compilado**; o `Streamer` real (seleção por rio, alturas, costuras) rodou fora do
  jogo com arquivos reais. Só em mundos com TerrainSR; nada é gerado de novo (precisa dos `c_`, então `FINE_VERSION` 5).
  - `Streamer`: níveis −3 (0,96 km, 3,75 m) e −4 (0,48 km, 1,9 m), com colisão, só em pedaços com rio ao lado e a menos de `[Streaming]
    RiverDistancesKm` "0.9,0.45" (a altura conta). `Q` = 16 (bordas dos nós em 1/16 de px nativo). `[Streaming] RiverGround` liga e desliga. Um tile de
    7,5 m não troca sob uma aeronave a menos de `FineHoldHeight` do chão (150 m em volta).
  - `Ground/RiverDetail.cs` (só números): superfície Catmull-Rom pelas amostras de 7,5 m, rugosidade, riachos de até ~15 m na largura real (o leito de
    11 m é aterrado), quedas de 1,2 m onde a água cai mais de 2–5 %: os degraus ficam em cotas fixas (`Stepped`), não ao longo do rio, então
    unidades e afluentes batem. Poço abaixo da queda, pedras no leito, cascalho na textura (`Splat.Paint` com `bed`), espuma nas quedas.
  - `FineStore.LoadRivers` lê `c_` e `g_` uma vez por unidade. `WaterStreamer.ShowDetails`: um input de nível por tile (queue + 3) e um de espuma.
  - Medido fora do jogo: costura com nível mais grosso <= 0,1 mm, entre vizinhos <= 6 mm; ~10 ms por tile em worker no .NET 8 (no Mono deve ser mais).
  - Logs: `around rivers 3.8 m within ...`, `tiles 1.9 m n / 3.8 m n / ...`, `[RIVERS] first water of the rivers' own ground ...`, `the finest in n tile(s)`.
  - Teste no jogo: TerrainSR ligado, voar abaixo de ~300 m sobre um riacho de serra: as quedas aparecem? a água treme ou falha nos degraus? o chão pula ao
    trocar? FPS e `hitches>16ms` com `RiverGround` ligado/desligado; pousar ao lado de um riacho.
- P14 painel no menu de voo (11/12/2026): **só compilado, não visto no jogo** (DLL no SP2_ALT); a seleção dos tiles, as distâncias e a imagem
  rodaram fora do jogo com o código real. Servidor 0.22.0, API 13 (no F6 o servidor antigo é trocado), `GENERATOR` igual. 74 testes.
  - `Ui/FlightPanel` (botão "Terrain Diffusion" no `MenuPanelScript`, como no Armor Mod; `AttachToExistingMenus` 1 s depois de um F6) e
    `Ui/FlightPanelScript` (não modal): imagem dos tiles, gerador, distâncias. `[COMPAT]` confere `MenuPanelScript.OnWidgetInitialized`.
  - `Ground/DetailDistances`: as 8 distâncias numa lista só (-4..3), gravadas nas 4 chaves de `[Streaming]`; um nível fino nunca passa de um
    mais grosso (`Set` empurra os vizinhos). `Version` sobe a cada mudança e o `Streamer.Select` relê; vale na hora, também pelo .cfg.
  - `Ground/TilePicture`: só números, pintada num worker (1,4–3,1 ms no .NET 8); cor por nível, igual à do rótulo do controle.
  - `/health` ganhou `activity` (`running` com metade gpu/cpu e segundos, fila `flight`/`start`/`map`, `finishing`, `planning`);
    `ServerProcess.Health` guarda a última resposta, pedida a cada 1 s com o painel aberto.
  - Logs: `[UI] flight panel opened`, `[STREAM] detail distances now (km): ...`.
  - Visto no log do voo de 11/12 (P13 em uso, tiles de 1,9 m no ar): uma pausa de 120–160 ms em ~30 % dos períodos de 15 s, às vezes dentro do
    `Apply`, às vezes fora. Suspeita, não provada: coleta de lixo do Mono, alimentada pelos vetores de cada tile (`float[257,257]` e
    `float[128,128,camadas]`), que não são reaproveitados.
- P14.1 memória reaproveitada (11/12/2026): **medido no Mono do jogo fora dele (mono-2.0-bdwgc.dll por ctypes); no jogo ainda não visto**
  (DLL no SP2_ALT). O jogo não tem coleta incremental: cada coleta para tudo (~90 ms com 100 MB de objetos no heap, ~230 ms com 200 MB).
  - `Ground/Buffers`: estoque de vetores grandes por tamanho (`Rent`/`Return`, `ReadFile`). O vetor vem sujo: escrever tudo ou pedir `cleared`;
    devolver uma vez, quando ninguém mais lê. `Streamer.Recycle`, `RiverDetail.Result.Recycle` (só com `preparing` e `ready` vazios),
    `RiverCurrent.Result.Recycle`, `ServerReply.Release`.
  - Lixo por trabalho, antes -> agora (MB): tile de 30 ou 7,5 m 1,0 -> 0; 1,9 m com rio 3,4 -> 0,26; chão fino vindo do servidor 7,7 -> 1,3 (os
    vetores guardados); correnteza 2,4 -> 0,17; água de um bloco 4 -> 0; janela do vento 4 -> 0. Saídas idênticas, também com 4 threads.
  - Saias: triângulos e normais feitos uma vez por resolução. Essa parte e os envios à Unity só compilam (não rodam fora do jogo).
  - Log: `hitches>16ms n (m in a garbage collection; k collection(s) in all)` na linha `[STREAM] tiles`: confirma a causa no jogo.
- P14.1 no voo de 11/12: pausas > 80 ms em 7 de 35 períodos com tiles novos (antes 35 de 90), todas as 7 durante uma coleta: causa confirmada.
- P15 biomas e teste das árvores (11/12/2026): **regras, plantio e pintura testados no Mono do jogo fora dele, com arquivos reais; instalado, nada
  visto no jogo**. O desenho das árvores (GPU Instancer) só compila. Servidor 0.23.0, API 14, `GENERATOR` igual (nada é refeito). 78 testes.
  - `sp2td/biomes.py` = `Ground/Biomes.cs` (mudar juntos; `tests/biome_cases.json`): linha das árvores (estação de 94 dias com média de 6,4 °C,
    Körner e Paulsen 2004), aridez de Holdridge (árvores caem à metade em 1,2, capim em 6), neve permanente (Ohmura 1992). 10 biomas.
  - Clima = mapa grosso já em disco (`worlds/<id>/map/<digest>/c_u_v.npy`, 48² células); o plugin lê direto ou pede `/climate?world&u&v` (404 =
    em fila). Interpolação bilinear + ruído só no plugin (`Reader.At`, `natural`), então o mapa difere até ~1 km nos limites.
  - `Splat.Paint` pinta pelo clima ([Splat] Biomes): chão de mata, capim verde ou seco, areia, terra, neve. 16 ms por tile em worker (antes 5).
    Tile pintado sem clima (`NoClimate`) é refeito quando ele chega. `Biomes.Wooded` (bosques e clareiras) serve à textura e às árvores.
  - Mapa: camada "Biomes" com legenda; `/map/probe` dá `biome`.
  - Árvores: `TreeModels` (modelos e tamanhos do `GPUITreeManager` do prefab da SPNIsland), `TreePlanter` (quadrados de 480 m, função do mundo,
    ~1,5 ms cada em worker), `TreeStreamer` (um renderizador por modelo; listas de matrizes montadas em worker; origem flutuante por
    `ApplyMatrixOffsetToTransforms`). Só onde o bloco de 30 m está na memória; refeito quando chega o chão de 7,5 m. Sem colisão.
    Config `[Trees]` (3 km, 40 por hectare) e seção Trees no painel de voo. ~100 mil árvores em floresta fechada com o padrão.
  - Logs: `[BIOME] climate of the ground: first unit ...`, `[TREES] n tree model(s) ...` (nomes, alturas, triângulos), `[TREES] first n trees handed ...`,
    `[TREES] n trees in m squares; ... main thread x ms`.
  - Falta: matas ciliares em áreas secas, colisão, arbustos e capim, textura das saias pelo bioma.
  - Teste no jogo, New World 2 (X, Z em km): floresta tropical (0, 92); savana (−15, 138); taiga (154, 15); tundra e neve (46, 15);
    semideserto (−61, 15). FPS com Trees ligado e desligado.
- P15.1 mostruário (11/12/2026, **só compilado**): botão no painel de voo, `Ground/TreeShow`: modelos de planta de `Environment/Trees/*` (cact1-4,
  jungle1-4, palm, tree1-6) em fileiras: uma por nível de detalhe (`ForceLOD`), a última pelo instanciador, com nomes. Log `[SHOW]`: altura, triângulos, shaders.
  A textura RoofPlates (camada 10 do MicroSplat) não é usada por nós: vaga para um capim verde. Não há capim, arbusto nem acácia no jogo.
- P15.2 espécies (11/12/2026; mostruário **visto no jogo**; o plantio novo rodou fora dele, desenho das espécies novas em massa não visto):
  - Funcionam: Tree1–4 (árvores de 6–10 m com copa larga; nas 1ªs capturas estavam enterradas e pareciam arbustos), Tree5 (cônica, 12 m, sem uso), Tree6 (20 m), com impostores e até ~1400 triângulos; Palm e Palm (group)
    com material convertido (220/660 triângulos, 1 LOD). cact1–4 e jungle1–4 perderam só as **ligações** do material (lido em
    `resources.assets`: shader e texturas nulos); as texturas estão em `Environment/Trees/textures` (cactos: br_bark_10 + br_flower_daisy; selva:
    br_bark_16 + br_leaves_oak_05, raízes de mangue) e `<modelo>/billboard`. `TreeShow.Convert` religa pelo nome do material (**não visto no jogo**).
    Cactos já plantados (`TreeKind.Cactus`); selva só no mostruário (5–24 mil triângulos). Desert Plant, Gnarled Bush e Dead Tree são completos e
    ficam nos terrenos da MaywarIsland; BananaPlant e FernMesh no JundrooAfbTerrain. O mostruário carrega os dois.
  - `TreeModels.AddSpare` (arbustos = copas das Tree1–3 com o tronco enterrado, `Model.Sink`), `TreeKind.Umbrella` (savana quente), arbustos até o semideserto, mata a até ~7 m acima da água de rios e lagos.
- P15.5 (11/12/2026; mostruário visto no jogo, estas correções **só compiladas**): o instanciador não tem versão do shader "Foliage" (copas das
  Tree1–6: aviso no Player.log), então `Convert` usa URP Lit com a cor da imagem de longe. O Foliage aumenta e vira cada placa de 0,5 m para a câmera;
  `TreeCrowns` refaz a copa (duas placas 2x maiores por placa; malha lida da GPU, porque não é legível em C#). Forma conferida fora do jogo. Selva e cactos ganharam cor (`Tints`): o material perdido
  coloria as texturas claras. Azul visto por baixo = reflexo do céu no verso das folhas (URP Lit não vira a normal): `_Smoothness` −0,04 zera. `TreeModels.Prepared/Distant`: a imagem de longe deles sai preta no instanciador (causa não achada); cactos ficam com a
  malha mais simples, selva vira o impostor da Tree4 ampliado. `TreeKind.Jungle`: mangue em costa quente e ~2 % da floresta tropical.
- P15.6 plantas novas e capim (11/12/2026): **plantio testado no Mono do jogo fora dele com blocos reais; instalado, nada visto no jogo**.
  - Novos tipos em `TreeKind`: Tree5 (`Cypress`, clima ameno e um pouco seco), Gnarled Bush (`Gnarled`, 12 % da savana quente), Dead Tree (`Dead`),
    Desert Plant (arbusto quente e seco), BananaPlant (arbusto da mata tropical), FernMesh (samambaia ×2,2–3,6 sob mata úmida), pedra `rock_small_b`
    (encosta íngreme e chão nu, ~0,5–2/ha). As plantas vêm dos `treePrototypes`/`detailPrototypes` dos terrenos de MaywarIsland, JundrooAfbTerrain e
    Breadcrumb_Grassy1 (`Resources.Load`); a pedra, de `Resources.Load("ERSideObjectsLog")` (ferramenta de estrada que aponta para o `rocks_prefab`) +
    `FindObjectsOfTypeAll`. Sem imagem de longe: `Model.Distance` (250–1500 m) com um `GPUIProfile` próprio.
  - Capim (`TreePlanter.PlantCover`, quadrados de 96 m, `Model.Cover`): 3 placas cruzadas com `grass1–8` e `br_flower_daisy_001` (URP Lit, alpha clip,
    normais para cima, sem sombra): tufos, juncos na beira da água (somem até 1,3 m acima dela), flores (clima temperado, em manchas), arbustos.
    `TreeStreamer` tem 2 camadas (árvores 480 m e capim 96 m), cada uma com lista e envio próprios. Config `[Trees] GroundCover`, `GroundCoverKm` 0,3,
    `GroundCoverPerM2` 0,35; painel de voo: "Grass and flowers", "Grass".
  - Medido fora do jogo (New World 2): capim 2,6 ms por quadrado (1 thread), 0,08–0,16 tufos/m² efetivos; mata tropical: bananeira 1400, samambaia 1100 em
    40 mil árvores; savana: Gnarled 570, Desert Plant 540; tundra a 2,8 km: só pedras.
  - Teste no jogo: o log `[TREES] n tree model(s)` lista os novos? (`no model ...`/`no picture ...` = faltou algo); capim e flores perto do chão, juncos
    nas margens, samambaias e bananeiras na mata (0, 92 km), pedras em serra; FPS com `GroundCover` ligado e desligado.
- P15.7 folhas, brilho do chão e sol nas encostas (13/12/2026): **só compilado; a regra das encostas rodou no Mono do jogo fora dele**.
  - Folhas e capim pelo instanciador: ele só tem as variantes de shader que o jogo usa; URP Lit com `_ALPHATEST_ON` criado por nós desenha a placa
    inteira. As folhas das AN usam `LitLeafShader` (recorta sempre, sem palavra-chave): `TreeModels.Leaf` copia `AN_Broadleaf_Leaves_1` e troca a
    imagem; `Instanced` faz o mesmo para toda folha/flor/impostor convertido (menos casca). Log `[TREES] grass and flowers drawn with a copy of ...`.
  - Chão: o MicroSplat da ilha (`MicroSplatKeywords` 159129: sem `_PERTEXSMOOTHSTR`, sem umidade) tira a lisura só do array `_NormalSAO`
    (DXT5 2048² × 12; R = lisura, B = AO, GA = normal). Lisura média por camada 0,07 (Dirt_2) .. 0,32 (neve); Mossy_Dirt_6 (chão de mata) 0,19.
    O brilho é o Fresnel do URP (reflexo do céu ≈ lisura + 0,04 em ângulo raso) sem oclusão na sombra. `GroundSheen`: cópia do array só nos
    nossos tiles (`ConvertTexture` -> `AsyncGPUReadback` -> worker -> `Compress` -> `CopyTexture`, uma camada por quadro), lisura × `[Look]
    GroundSheen` 0,5, chão de mata × `ForestFloorSheen` 0 e AO × `ForestFloorShade` 0,7, neve igual. Log `[LOOK] ground shine: ...`.
  - `Biomes.OnSlope`: a temperatura de cada ponto muda pela face da encosta (latitude efetiva = latitude − inclinação × face para o equador
    girada 22,5° a oeste; dT = 4 × (razão de sol − 1), −3..+2 °C), com a latitude do mundo (zonas ou `StartLatitudeDeg`). Encosta de 30° a 40°:
    sul +1,1, norte −2,0, oeste +0,6, leste −0,75 °C. Aridez, neve e linha das árvores seguem pelo `Grow`. Vale no plantio, no capim e na textura;
    o mapa não muda. `[Splat] SlopeSun` (0–2, 1).
- P16 árvores próprias, etapa 1 (13/12/2026): **plugin só compilado; shaders conferidos só pelo compilador HLSL do Windows (bundle não feito); o
  gerador da árvore e as texturas rodaram no Mono do jogo fora dele**. Ideia: trocar aos poucos os assets do jogo por espécies nossas (sem licença
  de terceiros), desenhadas por nós, sem o GPU Instancer.
  - `unity/TdVegetation` (Unity 6000.3.20f1, URP 17.3, ajustes copiados do ArmorModVFX, `m_StripUnusedVariants` 0): `Assets/Vegetation/TdTree.hlsl`
    (instância em `_TdTrees`, lista visível `_TdVisible`, vento, luz própria: sol do URP com sombras, céu por `_TdSH` = `RenderSettings.ambientProbe`,
    névoa; sem luzes extras), `TdTree.shader` (casca e folhas `_TD_LEAVES`; passes Forward, ShadowCaster, DepthOnly, DepthNormals, TdBake),
    `TdImpostor.shader` (8×8 direções hemi-octaédricas, 4 misturadas), `TdCull.compute` (esfera contra os planos com margem para sombras, 3 níveis,
    faixa de transição por dither). `Assets/Editor/BuildVegetationBundle.cs`: `Unity.exe -batchmode -nographics -quit -projectPath unity/TdVegetation
    -executeMethod BuildVegetationBundle.Build -deployTo C:\Geral\SP2_ALT\BepInEx\TerrainDiffusion`.
  - **Licença da Unity**: em 13/12 o modo sem janela falhou com "Legacy MachineBinding validation failed" (licença de 24/11 não vale mais neste PC);
    precisa abrir a Unity Hub logado para renovar.
  - Verificador de HLSL fora da Unity (scratchpad `hlsl/check.py`, `d3dcompiler_47` com os includes do URP do ArmorModVFX): todos os passes e
    variantes compilam.
  - Plugin `Vegetation/`: `Species` (números; só `oak`), `TreeGrower` (tronco com base alargada, galhos até um elipsoide de copa, ramos, placas de
    folhas com normais da copa e oclusão; LOD0 ~12 mil triângulos/1200 placas, LOD1 ~2 mil), `TreeTextures` (casca e galhos com folhas lobadas
    desenhados por código, mips que mantêm a cobertura), `VegetationBundle` (`BepInEx\TerrainDiffusion\tdvegetation`), `OwnTrees` (worker faz
    malha e texturas, ~3 s no Mono; thread principal cria os objetos e o impostor; culling em `beginContextRendering`; `RenderMeshIndirect`).
    `TreeStreamer`: `[Vegetation] Share` (0,5) das folhosas vira nossa, pelo lugar. Config `[Vegetation]`. Sem o bundle: aviso e tudo como antes.
  - Logs: `[VEG] shaders loaded ...`, `[VEG] our oak: model n triangles ...`, `[VEG] impostor picture: ... upright/flipped`, `[VEG] first n of our trees drawn`.
  - Desligado por padrão desde 14/12 (`[Vegetation] OwnTrees` false): a comunidade votou pelo visual do jogo; volta depois como opção do mundo.
  - Teste no jogo (depois do bundle): floresta temperada; nossos carvalhos ao lado das árvores AN? luz, sombra, vento, troca de nível, impostor de cima
    e de lado, FPS com `OwnTrees` ligado/desligado.
- P17 presets e instalador (29/12/2026): **instalador testado numa pasta de jogo falsa, com as bibliotecas e o modelo copiados deste PC; os
  downloads reais (2,8 GB), a tela no jogo e outras placas não foram testados**. Plugin 0.9.0, servidor 0.24.0 (API 14, `GENERATOR` igual).
  - `Presets.cs`: Low, Medium (= os padrões do cfg), High, Ultra; gravam 16 opções de `[Streaming] [Water] [Rivers] [Current] [Trees] [Look]`, nenhuma
    da chave de geração. "Custom" = os valores não batem com nenhum. Botões no diálogo WORLDS e no painel de voo; os controles continuam.
    Opção nova que pese no desempenho: pôr em `Rows()`.
  - `[Server] Folder` vazio = `BepInEx\TerrainDiffusion\server`; `ServerProcess.Python()` usa `python\python.exe` ou `.venv`. O cfg do SP2_ALT guarda o caminho do repositório.
  - `installer/pack.ps1` -> `dist/SP2TerrainDiffusion-Setup-<versão>.exe` (48 MB, fora do git; recusa se achar a pasta do usuário nos arquivos). Usa o
    pacote de runtime do .NET 10 mais novo do cache do NuGet. O zip interno é montado à mão: `CreateFromDirectory` do PowerShell grava `\`.
  - `installer/app/` (.NET 10 LTS, WinForms, autônomo, sem administrador; substituiu os `.bat`/`Install.ps1`): `Game.cs` (acha o jogo pela Steam, estado da
    pasta: nada/inacabada/mais antiga/igual/mais nova), `Engine.cs` (BepInEx 5.4.23.5 se faltar, Python 3.11.9 do NuGet, bibliotecas de
    `requirements.lock.txt` com sha256 (refazer com `installer/make_lock.py`), `server/install.py`; a DLL vai por último), `MainForm.cs`, `Program.cs`
    (`--silent --game "<pasta>" [--no-terrainsr] [--no-autoencoder] [--uninstall]`, log em `%TEMP%`). Não toca numa DLL em `scripts`.
    Uma opção nova com arquivo próprio: `models.EXTRAS`, `install.py --without`, caixa no `MainForm`, `ServerProcess.Has*`.
  - Complementos: TerrainSR e autoencoder marcados na 1ª instalação; depois as caixas mostram o que há, e desmarcar remove. Sem o TerrainSR
    `WorldDefinition.UsesFineGround` é falso e o mundo fica nos 30 m; sem o autoencoder os mundos que o usam não geram blocos (aviso no menu).
    Instalar não liga nada nos mundos: isso continua em Ground detail.
  - `install.py` apaga o export e os intermediários no fim (~4 GB); `prepared_model` usa o arquivo final mesmo sem eles. fp32: o instalador lê o
    `[Server] Precision` do cfg.
  - Testado em 29/12 numa pasta falsa (janela por automação): instalar, 0.8.0 -> 0.9.0, tirar o autoencoder, cancelar, desinstalar, recusas.
  - `gpu.primary_adapter` = placa com mais memória própria (notebook com duas placas), `device_id()` vai para o DirectML. Só há uma placa aqui: não testado.
  - `torchvision` e `ema-pytorch` são necessários (o `world_pipeline` os importa); `torch-directml`, git e os pesos do PyTorch não.
  - Falta: licença do código do mod (decisão do usuário).
- P17.1 (29/12/2026, 0.9.1): neve do shader, solos e pedra pelo clima, instalador que procura antes de baixar.
  - **Causa da neve em tudo**: os materiais `MS_SPN_High`/`Mid` têm `_SNOW`; `_SnowHeightAngleRange` = (480 ou 580 m, 200 m, cos 0,755, 1) põe neve acima
    disso em qualquer clima, por cima do splat. `MS_SPN_Low` não tem. A ordem das 12 camadas do terreno = a das fatias do shader (conferido).
  - `TerrainLook.SetSnow`: por tile, a neve do shader começa em `SnowLines.From` (98 % das alturas sem neve do tile); abaixo, neve pintada, que some entre
    31 e 41° como a do jogo. Assim tiles vizinhos com alturas diferentes não mostram degrau (≤ 1,3 % dos pontos mudam de cor com 300 m de diferença).
    `[Splat] ShaderSnow` desliga. `Biomes.SnowHeight` = altura da neve permanente de um clima.
    1ª versão, vista no jogo em 29/12: não funcionava. `MicroSplatTerrain.Sync` (roda no `Start` do tile, em todo `OnEnable` seguinte e no `SyncAll`) copia o material da
    ilha por cima do nosso. Agora `TileLook` (um por tile) repõe neve e brilho no evento `OnMaterialSync`. Qualquer ajuste em `matInstance` tem de passar por ele.
    Log: `snow height kept on n/n` na linha `[STREAM] tiles`: 108/108 no voo de 29/12.
  - `GroundSheen` nunca funcionou no jogo (`Graphics.ConvertTexture` recusava o array): agora copia a camada (`CopyTexture`) e desenha com `Blit`. Visto no log do jogo
    em 29/12 (12 camadas, 52 tiles); custa 2,6 s de main thread em 12 partes, uma vez por sessão.
  - 0.9.1.1: `Payload.Trim` mantém o 4º número quando não é 0; antes o instalador via 0.9.1.1 como igual à 0.9.1.
  - Mapa vazio no 2º voo da mesma sessão (relato de um tester): `MapOverlay.pool` guardava as imagens destruídas com a cena; `Build` agora a esvazia. Só compilado.
  - Janela do instalador: cabeçalho e rodapé fixos, meio rolável, redimensionável; zoom com Ctrl e +, −, 0 ou roda (60–200 %). `AutoScaleMode.None`: os
    tamanhos de 100 % ficam em `Remember`, `Rescale` aplica DPI × zoom, `Wrap` quebra os textos. Andamento e resultado ficam no rodapé. Vista só a 96 dpi.
  - `Splat.Weights`: cada solo × ruído próprio, ao quadrado, e só as 3 camadas mais fortes (`_MAX3LAYER`; Low só 2). Pedra: `RockSlope` 0,45 no seco ou
    gelado, `RockSlopeGreen` 0,7 no úmido; penhasco `Cliff_8` no seco. Rodado fora do jogo em relevo real e 8 climas (~20 ms por tile no .NET 10);
    **no jogo ainda não visto**. Ideia aberta: terra vermelha na camada RoofPlates.
  - Instalador `Reuse.cs` (`Finder.Search`, até 25 s): Python 3.11 (registro), bibliotecas uma a uma (`RECORD` confere o sha256 de cada arquivo), arquivos do
    modelo e dos complementos (cache do Hugging Face, Downloads, Documentos, Desktop, outras cópias do jogo: Steam, `Player.log` e `[Server] Folder`
    do cfg). `install.py --found` confere pelo sha256. Caixas "Already on this computer"; marcar o que não foi achado abre a escolha de pasta.
    Opções: `--look-in`, `--no-search`, `--fresh-python`, `--fresh-model`. `installer/app/library_sizes.txt` = MB aproximados por biblioteca (refazer ao
    mudar o lock). O cache do pip fica em `setup-temp` até a instalação terminar.
    Correção no mesmo dia, ainda como 0.9.1: a 1ª 0.9.1 copiava o Python de outra cópia do jogo com a marca `installed.txt` e pulava as bibliotecas
    ("No module named 'numpy'"). A marca saiu: `Finder.Missing` (dist-info + RECORD) é a única resposta.
- Civilização (30/12/2026): **plano**, em `docs/CIVILIZATION.md` (aeroportos primeiro; etapas C1–C7, bateria no subagente Sonnet). Scripts e números do
  teste de viabilidade: `server/data/civtest/` (fora do git).
- C1 civilização no mapa (30/12/2026): **servidor testado na CPU com as 4 regiões do New World 1; plugin só compilado** (DLL no SP2_ALT). Servidor 0.25.0, API 15,
  `GENERATOR` igual (nada é refeito). Nada muda no terreno. 90 testes (`tests/test_civ.py`).
  - `sp2td/civ/`: `cities.py` (cidades só pelo mapa grosso, melhor nota em 6 quadrados de 7,68 km), `links.py` (ligações entre cidades, rota pelos quadrados, ponto exato em
    cada divisa só com o chão e os rios da divisa, Dijkstra de 240 m), `settle.py` (`Region`: recursos, vilas por função, estradas, tamanhos, pedidos de aeroporto),
    `names.py`, `store.py` (`worlds/<id>/civ/<digest>/r_u_v.json`; `VERSION` refaz só os planos), `draw.py` (camada `civ` e `/map/probe`).
  - Divisa sem estrada de cidade ganha uma estrada vicinal no ponto mais fácil. O plano precisa do plano de rios da região e das unidades do mapa grosso a 46 quadrados.
  - Thread própria (`Server.civ_job`, `_civ_worker`), fora das filas da placa e do acabamento. Pedido pelo mapa (até o nível 3) ou por `GET /civ?world&u&v`.
  - "Airports", "Roads" e "Villages" vão em `civ` no `/world/open` e saíram da chave: `WorldDefinition.civilKey` guarda os valores antigos nela.
  - Medido: 6 cidades, 143 povoados, 30 pedidos de aeroporto, 1,3–3,8 s por região. Sobra: cidade em terra separada fica sem estrada (`brokenRoads`), ziguezague
    ao lado de rios, nomes juntos no nível 6. Mundo com rios desligados só tem as cidades.
  - Logs: servidor `[CIV] region (u,v) ...`. Teste no jogo: tecla M, Civilization (legenda, nomes, leitura sob o cursor); mudar "Villages" e ver que o terreno não é refeito.
- C2 mostruário das peças de aeroporto (30/12/2026): **testado no jogo pelo autoteste** (29 de 29 sem falha, colisão em todas, 15 de 15 portas abrem e fecham, avião parado e a 20 m/s sem salto); decolar e pousar não testados.
  - `Civil/GamePieces`: 24 peças (caminho do `Resources`, filho do prefab, `Sink` = metros de fundação enterrados). `Copy` copia só o filho debaixo de um pai **desligado**, tira os
    scripts da ilha e da rede antes de eles iniciarem (`Kept` = os que ficam), corrige camadas 0 e 11 para 23 (o jogo não olha 0 e 11), mede e tira só a
    guinada. `Mend` = material que não desenha vira cópia do `CorrugatedWhite`. `Building`/`HouseStyle` = `BuildingScript` do jogo com os estilos de Vetusta.
  - `Civil/HangarDoor`: porta por gatilho nosso (o `NetworkTriggerStateScript` exige a rede da ilha). `Civil/RunwayMesh` (só números): a pintura é recortada na malha, não sobreposta.
  - `Civil/PieceShow`: laje plana com pista de 600 × 30 m, 5 amostras de piso (3 pavimentos, terra e grama com a tag `dirt`), peças e 6 prédios. Botões em "Trial: airport pieces" no painel
    de voo; "Put me on the runway" = `Teleport.PutDown`. As árvores somem enquanto está aberto. Os prefabs das ilhas ficam na memória até a cena mudar.
  - Pisos do jogo: `AsphaltTarmac`, `ConcreteBare` (DalandBase), `Asphalt`, `ConcreteBareLight` (KunimitsuBase); 9 m por repetição.
  - Logs: `[SHOW] loaded <prefab> in n ms`, uma linha por peça (`PROBLEM:` = falhou), `[SHOW] pieces: n tried, n fine`.
  - `WW2_Hangar2` saiu quase preto numa foto de sol baixo; voltou à lista em 30/12 a pedido do usuário; de dia está normal. `Hangar_2` fica sobre um bloco de 4,9 m, enterrado por `Sink`. `Facade_A_01` traz dois andares por módulo. Casas sem porta: resolver na C6.
- C3 sítio e terreno dos aeroportos (30/12/2026): **servidor testado com o modelo; no jogo pelo autoteste** (Skogaset, regional: 755 raios na pista, erro médio 1,1 cm, máx. 3,2 cm; empurrado a 20 m/s,
  altura 2,48–2,52 m; 68 FPS). Sem ver: vegetação fora da pista (a câmera do teste não desenha o instanciador), chão de 7,5 m no jogo, o mapa, decolar e pousar. Servidor 0.26.0, API 16, `GENERATOR` igual. 102 testes
  (`tests/test_airfields.py`). Não há construção nem pavimento ainda (C4): só o chão plano.
  - `sp2td/civ/airfields.py`: `choose` (até 15 km do lugar que pediu; regional 1500/1200 m, local 900, terra 600, montanha 450; cai para o tipo menor se não cabe), `shape` (o terreno: plano inclinado só
    ao longo da pista; taludes 1:4 que terminam a 300 m), `Store`. `VERSION` refaz a escolha. Arquivos: `hydro/<digest>/s_a_b.npz` (chão de 60 m), `civ/<digest>/a_1_u_v.json`,
    `blocks/o_bi_bj.f32` (chão gerado do bloco aplainado), `blocks/air.txt` (de que plano são; outro plano = originais de volta).
  - Blocos nunca esperam: thread `_air_worker` escolhe quando a região tem plano de rios, civilização e os 16 `s_`; blocos e unidades finas novos já saem aplainados, os antigos são refeitos por `apply`
    (com `fine_lock` e `cond`, nesta ordem). Mundo salvo: jobs `survey`, os últimos da fila da placa.
  - `GET /airfields?world&since&x&z` = lista e o que mudou no disco desde a versão `since` (`run` troca quando o mundo é reaberto). Plugin `Civil/Airfields.cs` pergunta a cada 5 s;
    `Streamer.ReadAgain` relê blocos e unidades, mas não com uma aeronave a menos de 150 m do chão perto do aeroporto. Sem chão de rio (L−3/−4), árvores, capim ou pedras na área.
  - Mapa: pista no lugar e rumo certos na camada Civilization; leitura sob o cursor com cabeceiras, tamanho, altitude, inclinação e mão única.
  - Medido (New World 1): 30 pedidos, 30 lugares; escolha 1,6–6,8 s por região (13 s com Airports 2) na thread de menor prioridade; pista exata a 30, 15 e 7,5 m; regras conferidas por código
    independente. Fora dos 43 blocos salvos esse teste usou o chão de 240 m ampliado: em relevo real pode faltar lugar.
  - Servidor real: mundo salvo aplainado 11 s depois de aberto, com os `s_` prontos (45 s sem eles), 38 blocos sem aeroporto idênticos byte a byte; mundo novo, 9 blocos em 96 s, emendas iguais, 5 aeroportos
    logo depois. Custo extra num mundo novo estimado em ~2 s (0,06 s por ladrilho de chão); não comparado com uma rodada sem aeroportos.
  - Visto de passagem: no New World 1, 13 emendas entre blocos salvos com horas de diferença divergem até 2,3 m, sem aeroporto; causa não investigada.
  - Logs: servidor `[AIR] region (u,v) ...`; jogo `[AIR] n airfield(s): ...`, `[AIR] ground levelled for airfields read again ...`.
  - O autoteste vai ao aeroporto mais próximo, mede a pista por raios e empurra o avião a 20 m/s. O fim do teste está no Player.log: o LogOutput.log perde as últimas linhas.
  - Riscas claras nas divisas dos tiles (fotos de 30/12): a cor por vértice das saias ia sem converter para linear (0,33 aparecia como 0,61). Corrigido, **só compilado**.
- C4 aeroportos construídos (30/12/2026): **testado no jogo pelo autoteste** (regional, local e terra). Servidor igual (API 16).
  - `Civil/AirportPlan.cs` (só números: pavimento, pinturas, peças, luzes por tipo e lado, espelhado pelo Id) e `Civil/PavementMesh.cs` (uma malha no plano exato, topo 8 cm acima do chão, rampas de
    1 m em toda borda externa, pintura recortada; malha mais simples para as rodas, camada 12, terra com a tag `dirt`).
  - `Civil/Airports.cs`: pavimento aparece quando o chão desenhado (`Streamer.DrawnHeight`, 30 m ou mais fino) é o aplainado; prédios um por quadro até `[Airports] BuildingsKm`; luzes à noite até
    `LightsKm` (partículas com o material `RunwayLightsParticles` do jogo) e farol branco/verde. Prefabs carregados em segundo plano. Longe, o pavimento visto sobe com a distância (a colisão não) e os
    tiles com aeroporto usam `[Airports] GroundError` 0,1 px (com 1,5 a grama cobria as cabeceiras da pista de terra: onde o terreno já é quase plano a Unity simplifica mais do que os 8 cm).
  - Partida: `airfields.json` do mundo (vale só enquanto `blocks/air.txt` for o mesmo) -> até 12 aeroportos (`StartLocations`) com chão no disco, uma cabeceira por saída livre, ids `td-airport-*`, direto na lista
    do mapa (nada é gravado pelo jogo). Vale para mundos "Procedural only".
  - Mapa: botão direito perto de uma pista = "on runway NN" e "landing on NN" (5 km ou 3 km antes, rampa 6 %; com morro no caminho, até 8 % e mais perto). `SpawnGuard` agora constrói o chão também ao escolher um local distante na lista do jogo.
  - Sem taxiway paralela: a faixa aplainada não tem largura; os regionais têm alargamentos nas cabeceiras para dar meia-volta.
  - Logs: `[AIR] airport materials: ...`, `[AIR] <nome> (<tipo>): pavement of ...`, `[AIR] <nome> is up: ...`, `[MAP] n runway(s) of n airport(s) among the start locations`.
  - Bateria fora do jogo (336 traçados): sem sobreposição, malha fechada, números, luzes e sentidos certos; em 4 aeroportos reais o chão fica a 1 mm do plano. O PAPI passa da faixa aplainada
    (até 0,3 m na escala 1; mais em mundos menores): é posto sobre o ponto mais alto.
  - Medido no jogo (30/12, 2 rodadas): raios em todo o pavimento sem furo; a 20 m/s a altura não muda; sair pela borda, 11 cm; 64–68 FPS nos aeroportos contra 70 no início do mundo; construir um regional
    custa ~35 ms na 1ª vez, em quadros separados. Visíveis a 5 km. Não vistos: montanha, lista de locais de um mundo "Procedural only", F6 e troca de mundo, decolar e pousar, PAPI em voo, menu do mapa.
  - Autoteste: `tools/autotest.sh c2-test -td-airports` pula o mostruário e visita um aeroporto de cada tipo (raios, peças, fotos, rolagem, noite, aproximação, lista do jogo).
- C5a/b estradas (30/12/2026): **testado no jogo pelo autoteste** (principal, vicinal e trechos altos). Servidor 0.27.0, API 17, `GENERATOR` igual. Pontes, cruzamentos e
  acesso aos aeroportos (feitos na C5c, abaixo).
  - `sp2td/civ/roads.py`: rota da C1 refeita no chão de 60 m (`Laying`: Dijkstra num corredor, curvas, subida até 8 % na principal e 12 % na vicinal, mais onde o corte seria fundo).
    Na divisa de regiões: `stub` reto de ±300 m na altura do chão. `shape` = leito nos blocos e unidades finas (`DEEP` 0,25 m abaixo da pista). `VERSION` refaz só estradas e leitos.
    Arquivo `civ/<digest>/t_<versão>_<u>_<v>.bin`. `Store` do `airfields.py` guarda aeroportos e estradas; `/airfields` diz a pasta e os arquivos.
  - Água nunca muda; chão a < 3 m acima do nível pintado não é aterrado. Na borda do bloco só valem amostras molhadas (`NEXT`): os níveis pintados sob as margens diferem entre vizinhos.
  - Plugin `Civil/RoadNet` (arquivos, busca) e `RoadMesh` (só números): trechos de 480 m; a pista passa 0,12 m acima do chão desenhado e 2,5 m acima da água (`RoadWater`), com rampa de 8 %; onde
    o chão fica > 2,5 m abaixo vira tabuleiro. `Civil/Roads`: trechos perto da câmera feitos em worker, refeitos quando muda o chão na memória; colisão até 1,5 km; o que se vê sobe com a distância.
    Sem árvores, capim nem rugosidade do chão de rio na pista. Config `[Roads]` Enabled, RadiusKm, GroundError; painel de voo e presets.
  - Medido (New World 1, região (0,0)): 552 km, 31 estradas, 3,5 s; 690 trechos com chão: ~1270 triângulos, 0,4 ms em worker, até ~4 ms ao criar; emendas exatas; chão acima da pista em 15 de 548 mil
    pontos (máx. 18 cm). FPS igual com e sem estradas.
  - Sobra: 2,2 % das principais e 0,7 % das vicinais ficam > 10 m acima do chão (até ~110 m sobre ravinas), porque o bloco cava o rio mais fundo do que o plano sabe; pode ser um viaduto de 800 m sem
    pilar (New World 1, X 13, Z −49,5 km). Divisa com região ainda sem plano: degrau até ela ser planejada. Raras vicinais com até 30 % de subida.
  - Logs: servidor `[ROADS] region ...`; jogo `[ROADS] n road(s), ...`, `[ROADS] n stretch(es) built ...`.
  - Autoteste: `tools/autotest.sh c2-test -td-roads` (ou `-td-road=<estrada>/<trecho>`, repetível).
- C5c pontes, cruzamentos e acesso aos aeroportos (30/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (4 trechos, também com o preset Low e com chão de 30 m só até 2 km). Servidor 0.28.0,
  API 18, `GENERATOR` igual; `roads.VERSION` 4 (estradas e leitos refeitos, blocos não).
  - Servidor (`roads.py`): estrada do pátio de cada aeroporto até a rede (`_access`); quem chega perto da ponta de outra termina nela (`TO_END`); trecho que corre ao lado da estrada em que entra é cortado
    (`_beside`); rio se atravessa, não se segue (`IN_RIVER`, `BY_RIVER`). Aterro de no máximo `FILL` 18 m: mais fundo vira ponte (antes havia paredões de até 141 m). `airfields.keep`: estrada não muda o plano do aeroporto.
  - `RoadNet`: `Joint` (T numa estrada, ou nó de pontas) e `Mouth` (a boca na outra). `RoadMesh`: alturas igualadas em 24 m, guarda-corpo de 0,8 m com colisão, pilares a cada 30 ou 60 m, muros nas cabeceiras.
    `Foot` = chão mais baixo sob as laterais. `Build(..., settled)`: depois de 4 recusas o trecho é feito mesmo com o chão muito acima do plano.
  - `RiverDetail.Flat`: a menos de 8 m de uma estrada o chão de 3,75/1,9 m usa os triângulos do chão de 7,5 m (a curva suave passava até 2,5 m por cima da pista). `StreamField.Lowest/Highest` incluem os 15 m.
  - `Roads.StandNow`: o teleporte do mapa sobre uma ponte põe o avião no tabuleiro (antes caía no rio). Um trecho novo só aparece depois de conferido que o chão à vista é de 30 m ou mais fino.
  - No jogo: 9 medições por mundo, nenhum ponto da pista sob o chão, nenhum trecho sobre chão grosso; ~11 mil raios, todos na pista; rolagem a 15 m/s sobre as pontes sem salto; FPS igual com e sem estradas
    (diferença até 5). O único aviso `PROBLEM` (vão de 3,24 m, limite 3,2, à beira de um penhasco) é do limite do autoteste: o muro desce até o chão.
  - Fora do jogo (escalas 0,5, 1, 2, 3, relevo ×2, chão fino simulado): chão acima da pista até 15 cm em 44 de 9,6 milhões de pontos; vãos até 0,5 m (1,5 m com relevo ×2); emendas <= 1,2 cm.
  - Sobra: degrau de 11–16 cm entre estrada e pátio em 4 de 7 aeroportos; 5–6 cm em 3 cruzamentos (22 cm num da escala 0,5); guarda-corpo dentro de outra estrada em 1 lugar nas escalas 0,5 e 2; Dagvoll sem estrada;
    viadutos longos ao longo de vales (6/8); `RoadsEnabled` desligado com o avião numa ponte = ele cai.
  - Autoteste: `-td-coarse` repete tudo com Low e com chão de 30 m só até 2 km; `c2-test-sr` = cópia com TerrainSR.
- 0.9.2.1 árvores perto dos aeroportos (30/12/2026): **testado no jogo pelo autoteste** (regional, local e terra, sem TerrainSR); só plugin, nada é gerado de novo. Montanha não vista.
  - `Civil/Clearance.cs` (só números): superfícies livres sobre o plano da pista. Regional = FAR Part 77 (faixa de 152 m, 1:34, lados 1:7, folga 6 m); local = ICAO código 2 (80 m, 1:25, 1:5, 4,5 m); terra e
    montanha = código 1 (60 m, 1:20, 1:5, 3 m). Cabeceira sem saída só tem a superfície lateral. `Field.Clear` = alcance, `Airfields.Near` = quais valem num quadrado.
  - `TreePlanter.Fits`: chão + altura da árvore como é desenhada (`TreeStreamer.Tall`) tem de caber; `Counts` aumenta a altura por manchas e acaso, daí a borda difusa; senão árvore menor, arbusto ou nada.
    A mesma regra (`Wood`) abre o chão de mata na textura; `Streamer.Repaint` repinta quando a lista de aeroportos muda.
  - Capim, flores e pedrinhas (`TreeKind.Pebble`) na área plana, fora de pavimento e prédios (`Field.Built`). `[Airports] TreeClearance` (0–3, 1).
  - Medido: 0 árvores acima das superfícies (antes 61–1225 por aeroporto); pista visível a 1500, 800 e 300 m numa rampa de 6 %; 66–69 FPS com 300 árvores por hectare.
  - Autoteste: fotos `*-in-<m>-screen.png` pela câmera do jogo e a linha `[AUTO] trees:`.
- C6a traçado das vilas e cidades (30/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (Skogaset e 4 vilas; os prédios vieram na C6b). Servidor 0.29.0, API 19,
  `GENERATOR` igual; `roads.VERSION` 6, `villages.VERSION` 4 (= `Villages.cs` `Version`: mudar juntos). Testes: `tests/test_villages.py` (15).
  - `sp2td/civ/villages.py`: `lay` depois das estradas, da cidade maior à vila menor. `_Site` (onde se pode construir), `_Village` (rua, ruelas, lotes pela função, `ground` = superfície suave sob os lotes), `shape` nos
    blocos e unidades finas. Arquivo `civ/<digest>/v_<versão>_<u>_<v>.bin`. Tipos: House, Barn, Hall, Work, Block, Depot.
  - `cityplan.py` (`City`): ruas longas paralelas à principal, curtas a ligá-las (tipo de estrada `avenue` = 3, asfalto), pontes de até 260 m numa a cada três; prédios até ~14 andares no centro, fileiras, casas, galpões
    na borda. Compara até 5 lugares a 500 m um do outro.
  - `Waters`: o plano dos rios só vale nas bordas dos blocos; dentro, o rio real passa a até 1 km das células. `valleys.carve` roda no chão de 60 m e acha quase o mesmo curso (mediana 0–30 m). Prédios a mais de
    3 m do chão planejado: 89 -> 6 de ~4400.
  - Medido: 5 cidades com 647, 1088, 1505, 1300 e 87 prédios (Moorheim, em montanha); 26–49 s por região (antes ~20 s), na thread de menor prioridade. Ruas: 0 pontos sob o chão, degraus <= 7 cm; blocos vizinhos iguais.
  - Sobra: em alguns blocos 10–17 % do rio real fica a mais de 150 m do previsto; Nimitinga tem um prédio à beira de um canal (62973, −19541); Langaldal tem 21 casas com o chão até 2,5 m acima do planejado (a
    C6b deve usar o chão real e tirar as impossíveis); com TerrainSR um vão de 3,3 m sob uma rua de Skogaset; ruas de até 26 % em trechos curtos.
  - FPS sem TerrainSR (árvores a 10 km, 300/ha): 31–66 na cidade e 21–69 nas vilas entre rodadas iguais; com TerrainSR 17–55. As ruas custam ~1 ms por quadro (2 com TerrainSR), as árvores 3–8 ms. As medidas pegam as
    árvores ainda sendo plantadas (levam mais de 1 min a 10 km). A causa da variação não está provada; o gerador trabalhando ao fundo é só parte dela.
  - Mundo salvo com TerrainSR: quando o plano de uma região chega, as unidades de 7,5 m já salvas são refeitas de uma vez e os pedidos novos esperam (~42 s medidos), uma vez por região.
  - Autoteste: `tools/autotest.sh c2-test -td-villages` (~3,5 min; com TerrainSR ~5,5; `-td-cost` = FPS sem ruas e sem árvores). As linhas `[AUTO] time by ...` dizem onde o tempo dele vai. Esperar por `Settled`
    (chão pronto), não por pausas fixas.
- C6b casas e prédios (30/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (2 cidades e 4 vilas). Só plugin; servidor e `GENERATOR` iguais, nada é gerado de novo.
  - `Civil/HouseMesh.cs` (só números): malha de todos os prédios de um quadrado de 240 m (`Villages.Square`). `Part` = material. De perto: janelas, portas, degraus, rampas, silos, chaminés; de longe: caixas com telhado, uma cor
    por parte (textura de pontos com URP Lit). Estilo pelo clima e função (`Choose`). `Roll` tem de ser chamado igual perto e longe. Piso = chão real mais alto + 0,2 m; base até o mais baixo; desnível grande ou água = não aparece.
  - `Civil/Houses.cs`: até `[Buildings] NearKm` (1,5) completo, com sombra e colisão; até `RadiusKm` (6) simples; só com o chão de 30 m à vista; refeito quando muda o chão na memória; um quadrado por quadro. 39 materiais
    do jogo (fachadas por `Resources`, chapas, madeira e telhas dos prefabs do `Middleton`, `BuildingA_00` e `LighthouseCabin`). `uv2` = variação de cor e janelas acesas; a emissão fica preta de dia.
  - Colisão nova nunca nasce em cima do avião: `Walls` do quadrado fica desligado até ele sair (`Occupied`); sem isso o jogo destruiu o avião num teste. `StepOut`: o teleporte ao chão acha um lugar onde o avião cabe.
  - Medido: 0 problemas em ~2000 prédios visitados por mundo (piso, base, paredes e telhado por raios); até 0,6 ms por quadro; 2,7 ms para criar um quadrado; ~100 mil triângulos numa cidade.
    Fora do jogo (4470 + 3017 prédios): nada aberto por baixo, 0 invasões entre prédios, 0 portas sem degrau; 1 degrau 0,4 m dentro da rua (Skogaset, TerrainSR), 3 celeiros sem rampa porque há uma casa na frente.
  - Sobra: o quadrado inteiro fica sem colisão enquanto o avião está encostado num prédio dele; o teleporte não olha a inclinação do lugar (avião escorrega em rua inclinada); casas simples ficam escuras à noite (C6d).
  - Logs: `[HOUSES] materials of the buildings: ...`, `[HOUSES] n square(s) built ...`. Autoteste: `Houses.Swap` compara perto e longe; as fotos com `hold` tinham deixado a câmera do jogo 1,5 km deslocada (agora `Resting`/`Rest`).
    As medidas de FPS das vilas na C6a foram feitas com esse defeito.
- C6c fazendas (30/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (os 17 cultivos vistos; arroz, cana, banana e dendê só plantados à força numa região temperada). Servidor 0.30.0, API 20, `GENERATOR` igual; `roads.VERSION` 7, `farms.VERSION` 2
  (= `Farms.cs` `Version`: mudar juntos). Fazendas não mudam o chão; as estradas novas têm leito, então os blocos com estrada são refeitos a partir do original. Testes: `tests/test_farms.py` (13).
  - `sp2td/civ/farms.py`: `choose` (na escolha da região: solo, clima, rios, costa, cidades, estradas; pequenas e variadas só perto de vilas, o resto gigantes de uma cultura ou gado) e `lay` (depois das estradas e vilas:
    cada propriedade cresce da sua frente na estrada e disputa as células com as vizinhas; em planície seca e aberta, malha para norte e leste e círculos de irrigação). Arquivo `civ/<digest>/f_<versão>_<u>_<v>.bin`.
    Estradas novas: tipo 4 = ramal de terra, 5 = segunda ordem, 6 = trilha; muitas não acabam em cidade.
  - 17 cultivos (ordem de `CROPS` = `Crop`). Controle do mundo "Farms" (`FarmDensity` 0–2), config `[Farms]` Enabled e RadiusKm, painel de voo e presets.
  - Plugin: `Farms` (arquivo e busca: `At`, `Touches`), `FieldMesh` (só números: folha de cada cultivo sobre o chão desenhado, recortada por estradas, casas, água e encostas; cercas, parreiras, irrigação à parte), `CropArt`
    (texturas por código), `Fields` (quadrados de 960 m, worker), `FarmThings` (gado, fardos, cochos). Plantas, árvores de pomar e gado saem do `TreePlanter`. Longe, a cor vem do `Splat`.
  - `RoadWater.FromRivers` = metros até a margem do rio estreito pela linha do `r_`; o nível do `w_` a cada 30 m dava bordas em losango.
  - **Defeito antigo corrigido** (`HybridMask`): com `FalloffKm` 10 no cfg o voo afundava terra seca a até 10 km das ilhas vanilla, com as estradas em cima; agora a rampa é no máximo metade do lago do mundo.
  - Encosta: `Farms.Steep` = limite de cada cultivo no chão real (o plano só conhece 240 e 60 m); acima disso a mata continua dentro do campo. `FieldMesh`, `TreePlanter.Wild` e `Splat` usam o mesmo limite.
  - Medido (New World 1, região (0,0)): 1275 fazendas, 13752 campos, 2089 km² (52 % pasto, 16 % milho, 13 % colza); fora do jogo, 240 quadrados: nada na estrada, em casas ou sob o chão; 0 de 3477 construções na pista.
    No jogo: até 3,5 ms na thread principal por quadrado, 0,3–0,8 milhão de triângulos sem TerrainSR e 0,8–2,4 com; 0–5 FPS a menos sem TerrainSR, 5–11 com (4 rodadas).
  - A 14 FPS num ponto novo com TerrainSR: o gerador trabalhava e a memória da placa encheu (`[GPU] the card's memory is full`), igual sem as fazendas.
  - Sobra: 0,3–0,7 % dos pontos das folhas ficam até 0,3 m sob o chão (0,75 m com TerrainSR); o número de km² do plano inclui o que rio, estrada e encosta tiram depois.
  - Logs: `[FARMS] n pictures of crops drawn ...`, `[FARMS] n square(s) of fields built ...`. Autoteste: `-td-farms` (~5 min; com TerrainSR 7–14); no fim ele planta à força os cultivos que o mundo não tem.
- C6d vilas e cidades vivas (31/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (Skogaset, Ranerfors e 2 vilas, de dia e de noite). Servidor 0.31.0, API 20, `GENERATOR` igual; `villages.VERSION` 6 (= `Villages.cs`, 13 colunas), `farms.VERSION` 3. Sem pessoas, carros nem aviões (pedido do usuário).
  - `sp2td/civ/yards.py`: o que não é casa entra como linha entre as casas do `v_`. Tipos 6–18 = formas nossas (`Civil/YardMesh.cs`: toras, brita, píer, pátio, laje, parque, campo, parquinho, cemitério, feira, caixa-d'água,
    fardos, caixotes); de 100 em diante = modelo do jogo, lugar na lista `THINGS` = `Civil/Things.cs` (mudar juntas, só acrescentar no fim). `Cover` = fica no chão como ele é e outras coisas podem ficar em cima.
  - `Civil/Things.cs`: copia cada modelo do prefab uma vez (`GamePieces`), um por quadro, visto a ~90 vezes o seu tamanho × `[Buildings] PieceDetail`; caixas de colisão nossas onde o prefab não tem.
  - `Civil/Streets.cs` (só números: calçadas, postes, fios, árvores, a partir das estradas e casas) e `StreetMesh.cs` (parte da malha de cada trecho do `RoadMesh`: meio-fio, faixas de pedestre, postes). Árvores de rua, parque e
    quintal saem do `TreePlanter` (`Town`). `Smoke.cs` = chaminés com a partícula `EFXM-Smoke` do jogo.
  - Luzes: o jogo só tem 4 luzes por objeto, então são desenhadas. `StreetLights.Pool` = URP Unlit que **multiplica** o que está desenhado (DstColor + One): lâmpada ÷ (céu + lua), recalculado a cada 0,5 s. Dois discos que se cruzam se
    multiplicam: manter os raios menores que a distância entre postes, e um campo com 4 mastros usa um disco só. `Front` = o mesmo nas fachadas. O tom do jogo satura cores fortes: o brilho das lâmpadas é quase branco, senão sai vermelho.
  - `Civil/NightMesh.cs`: janelas acesas por cima das escuras (retângulos medidos nas texturas do jogo, `Glazed`; quartos desenhados por `CropArt.Panes`), lampiões das praças.
    Não chamar `Roll()` ali: perto e longe precisam sortear igual. `Night` fica com quem mostra a malha (não volta para o estoque).
  - Config `[Buildings]` Pieces, PieceDetail, Smoke, SmokeKm; `[Streets]` Posts, PostsKm, Lights, LightsKm, LightOnGround; painel de voo e presets.
  - Janelas ao longo da noite: `StreetLights.Fall` sorteia, a cada anoitecer, quando começam a apagar (19:18–21:48), quanto demora (3,6–6,2 h), quantas ficam (10–24 %) e quando as primeiras voltam (4–5 h); `Awake` = parcela
    acesa agora. `HouseMesh.Turn` = a vez de cada janela, sorteada de novo por noite; `Houses.Shine` ordena os triângulos e as partículas por ela e só muda quantos são desenhados.
    O brilho próprio das fachadas do jogo fica desligado: no shader delas (`_EmissiveThreshold` = parcela acesa) o sorteio das janelas é o mesmo da cor da parede (uv2), então não dá para mudar por noite.
  - Prédios em camadas (31/12/2026): `cityplan._towers` = torres de 15–26 andares no centro de cidades de 50 mil habitantes ou mais (uma a cada 16 mil, até 14, a 70 m ou mais umas das outras, abaixo das rampas dos aeroportos:
    `_sky`); `HouseMesh.Tiers` = as camadas, e o recuo dos últimos andares em um terço dos prédios de 8–14 andares. Luz vermelha no topo a partir de 13 andares (`StreetLights.Beacons`).
  - Perto de quintais e pátios (3–10 m) o chão de rio usa a malha de 7,5 m (`RiverDetail`, `Villages.Known`): sem isso o capim atravessava o piso com TerrainSR. Pátio passa por cima de córrego (`YardMesh`, `culvert`).
  - Medido: Skogaset 1147 de 1147 prédios bons, Ranerfors 525 de 525, Pireruna 148 de 148, Talequeba 172 de 173 (1 em encosta); 35 km de calçada e 1219 postes em Skogaset. FPS com / sem prédios: 58 / 60 em Skogaset (45 / 53 com
    TerrainSR), 65 / 66 em Pireruna, 60 / 66 em Talequeba com TerrainSR, 59 em Ranerfors; à noite 51–57 (38 com TerrainSR). As medidas variam ~5 FPS entre rodadas: as árvores ainda estão sendo plantadas.
  - Sobra: vão de 3,31 m sob uma rua de Skogaset com TerrainSR (114/0, já conhecido); 1 ponto de rua 3 cm sob o chão em Pireruna; um lote de Talequeba perde a olaria porque um córrego passa por ele. O plano de uma região leva ~100 s
    com o jogo aberto, uma vez, na thread de menor prioridade.
  - Logs: `[LIGHTS] night falls: windows go dark one by one from ...`.
  - `server/tools/game_prefabs.py` = lista e fotografa os modelos dos prefabs do jogo (84 peças em `GamePieces`; as que sobraram estão no plano da C6e em `docs/CIVILIZATION.md`).
- C6e instalações, rodovias grandes, túneis e ferrovias (31/12/2026): **testado no jogo pelo autoteste, sem e com TerrainSR** (não vistos: o controle "Railways" no menu e as cores novas do mapa). Servidor 0.33.0, API 22, `GENERATOR` igual; `store.VERSION` 6, `roads.VERSION` 9 (= `RoadNet.cs`), `villages.VERSION` 9 (= `Villages.cs`),
  `FINE_VERSION` "6". Sem pessoas, carros, trens nem aviões. Mundo: controle "Railways" (`RailDensity` 0–2). Testes: `test_sites`, `test_dams`,
  `test_junctions`, `test_rails`.
  - Lugares: `sp2td/civ/sites.py` (`choose` na escolha da região por recurso; `lay` depois de estradas e vilas): usina nuclear e a carvão, refinaria, porto, mina a céu aberto, petróleo, eólica, solar, observatório, faróis, torres de vigia,
    antenas, postos de combustível, linhas de energia. São lugares do `v_` com `tier` "site"; a função é um índice em `sites.FUNCTIONS` = `Villages.cs` `Functions` (só acrescentar no fim). Plugin: `SiteMesh.cs` (formas nossas; `STACKS` = pilhas de contêineres), `Things.cs`
    (modelos do jogo), `Splat`/`Streamer.PitsChanged` (pintura das minas).
  - Barragens `dams.py`: escolhidas antes das estradas, em rio íngreme; `ground` fecha o vale, `flood` enche, `behind` tira a água que aparecia abaixo do muro no chão fino, `lines` corta as linhas dos rios. O muro usa a pedra do castelo do jogo.
  - Estradas `junctions.py`: rodovia dividida (tipo 7) perto das cidades grandes, trevo em trombeta (rampas 8), rotatórias (9). Túneis onde o corte passaria de `CUTTING`: pontos com a marca `TUBE`; `TunnelMesh`, `Cutter`, `CutGround` abrem o
    chão do Unity nas bocas. `roads._even`: duas estradas pequenas que se cruzam ficam na mesma altura; ramal nunca acaba dentro de um trevo.
  - Ferrovias `rails.py` (tipo 11): só carga, do interior ao porto; nenhuma passa por todas as cidades (pedido do usuário; passageiros ficam para metrópoles). A rede cresce do porto para minas, usinas, refinaria e vilas de grão, madeira ou
    minério; região sem porto manda uma linha a uma vizinha (`borders`, igual dos dois lados). Rampa normal 2 %, até 2,8 %, nunca acima de 3,5 % (`STEEPEST`; limite pedido: 3 graus = 5,2 %). Raio mínimo 170 m. Cruza rodovia por
    cima e estrada pequena no mesmo nível, com a estrada levada à altura dos trilhos (`bend`, `under_branches`).
    `_climb` = busca com altura própria (cara: ~60 % do tempo); `_left` = o que falta no mínimo; `BAND` = faixa de alturas da busca fina; `PATIENCE` = estados que uma região pode visitar, depois disso não nasce
    linha nova. `bores(..., over)`: a boca de um túnel nunca fica debaixo de uma estrada que passa por cima.
  - Plugin das ferrovias: `RailMesh.cs` (parte do `RoadMesh`: brita, dormentes, trilhos; só perto, com `[Streets] PostsKm`; `Way.Beside` = trilhos ao lado, sem mureta entre eles), `RailArt.cs` (texturas por código, dormentes com o material do jogo). Pátios a mais de 60 m de rios (`_Tracks.brook`): um riacho no lote
    tirava as peças. Passagem de nível = a estrada é cortada em `RoadNet.Cross` e as pontas ficam na linha do meio dos trilhos.
  - Água (31/12/2026, visto no jogo): o jogo deixa o nosso relevo fora dos dados de profundidade do Crest, então ondas de mar corriam sobre rios de meio metro e sobre os campos ao lado, e o nível pintado sob terra
    seca (0,3–2 m abaixo do chão até 1,2 km da água) aparecia em montanhas distantes. `CrestWater.UseGround` liga `DepthLod.IncludeTerrainHeight` (`[Water] CalmShallows`) e enfraquece a espuma de praia perto de
    água elevada (`ShoreFoamDepth`, `ShoreFoam`: sem isso os rios ficam com margens brancas); `LevelSink` baixa o nível sob terra seca com a distância da água (`SinkPerKm` 40, até 60 m), só no que vai para o Crest: os
    arquivos, `LevelAt` e `RoadWater` não mudam. Em 68 blocos nenhuma margem se moveu; terra seca a menos de 1 m do nível: 122 -> 37 km². Custo: até 0,4 ms por quadro no porto com TerrainSR.
  - Medido no jogo: ~60 mil raios em trilhos e estradas, 4 acharam chão por cima (até 14 cm, com TerrainSR), nenhum buraco. FPS sem / com TerrainSR: porto 67 / 42–54, barragem - / 59, trevo 75, usina solar 74, nuclear 62.
    Os `PROBLEM` de 6–12 cm nos pátios de aeroporto são a rampa de 3 m com que a estrada de acesso acaba, não um degrau.
  - Pátio de carga perto de rio: uma regra que o afastava da água foi testada e tirada (deixava a região (0,0) sem ferrovia).
  - `villages.Waters` só usa o levantamento dentro da região (`rim`): fora dela falta parte e o rio nascia num chão a zero, o que cavava desfiladeiros falsos de até 100 m no plano.
  - Um plugin com outra `Version` que os arquivos do servidor espera as estradas para sempre: depois de mudar a versão, fechar e reabrir o jogo.
  - Autoteste: `-td-look=nome,x,z,raio[,rumo,altura];...` fotografa qualquer lugar (nome começando com `tube` = túnel, `rail` = ferrovia mais próxima, com raios); `-td-cost` = FPS sem cada parte.
- Autoteste no jogo (`Diagnostics/AutoTest`, só com `-td-autotest`; desligado de outro modo): `tools/autotest.sh [mundo]` abre o SP2_ALT, voa, teleporta ao início do mundo, monta o mostruário,
  fotografa, mede (`[AUTO]`) e fecha o jogo em ~3 min; liga `LoadOnStart` do ScriptEngine só durante o teste e devolve tudo. Usa o mundo `c2-test` (cópia do New World 1). Abre na tela do usuário:
  pedir antes. Etapas novas: acrescentar passos em `Steps`.
  Vários testes no mesmo jogo aberto (31/12/2026): `tools/autotest.sh open [mundo] [palavras]` em segundo plano, `wait`, e depois de compilar `next [palavras]` (recarrega o mod pelo ScriptEngine dentro do voo e testa de novo, sem
  abrir o jogo: ~80 s por cidade); `close` fecha e o `open` devolve as configurações. Outro mundo ou mudança no servidor = fechar e abrir. `-td-at=Nome,Nome` = só essas vilas; `-td-lamps` = luz do chão em várias forças; `-td-late` = as janelas em 6 horas de uma noite e 2 da seguinte.
- Material do jogo ainda sem uso (lido em `resources.assets` por um leitor próprio, 11/12/2026): texturas de capim `grass1`–`grass8` (tufos verdes,
  taboa/junco, flores, arbusto; 128–256 px, nos detailPrototypes dos terrenos Breadcrumb_Grassy1/2 e Maywar), `Ferns`, bananeira; solos `Grass`,
  `GrassHill`, `Moss0002`, areias `SoilBeach0074/0088`, terra vermelha `Gravel0160_1_S`, rocha árida `RocksArid0032`/`Cliffs0258`, `black_rock`, `Ice2`;
  malhas `rock_small_b` (80 triângulos) e `MountainBaseRock`. Faltam: pedras variadas e modelos de capim em 3D (basta cruzar placas).
- Catálogo dos assets: `server/tools/game_catalog.py` (leitor próprio do formato 22 da Unity 6, sem type trees) gera
  `server/data/catalog/index.html` (fora do git): miniatura de cada textura e malha de `resources.assets`, `globalgamemanagers.assets`, `level*` e
  `sharedassets*` (6085 itens, ~6 min, ~200 MB), página em `game_catalog.html`: pastas (caminho do `Resources.Load`, senão o prefab/cena que usa
  o item e até 3 níveis de filhos), busca, painel à direita (dados, materiais, quem usa, texturas/malhas ligadas) e 3D em WebGL próprio (girar,
  mover, zoom, perspectiva/ortogonal, arestas; malhas em `m/<id>.js`, porque file:// recusa fetch). Abre do disco no Chrome; o navegador do app
  só abre por `.claude/launch.json` ("asset-catalog", porta 47900). Sem imagem: 78 texturas crunched (ícones) e 32 malhas comprimidas.
  As malhas das árvores AN se chamam `LOD0`/`LOD1`.
- Árvores no jogo (log de 11/12, 10 km e 300 por hectare): até 4,5 milhões desenhadas a 45–55 FPS. Cada quadrado levava ~2 s na CPU: `IsEmpty` do
  `ConcurrentDictionary` em `FineStore.Height` pega todas as travas (o vento lia por ali também). Sem ele, 12x mais rápido fora do jogo com 2
  workers. Entregar a lista custa ~17 ms por milhão na thread principal: com muitas árvores, é entregue com menos frequência.
- Desligamentos do PC: cortes de energia (Kernel-Power 41, BugcheckCode 0) com o modelo na GPU, um deles com o jogo fechado.
  Mais um em 10/12 11:51, com o fp8 emulado na GPU (picos de 387 W).
  Outro em 10/12 18:14: treino curto na GPU (média 97 W, pico 242 W) com a CPU ocupada pela compilação do MIGraphX.
  Não juntar GPU com compilação pesada na CPU; conferir se outra sessão está rodando algo.
  Antes de rodar o modelo por muito tempo: commit e log dos sensores em disco.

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

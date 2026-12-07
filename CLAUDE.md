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
  `state.json` = mundo atual), `Pregen` (estado da pré-geração; real na P4), `MiniJson`/`Json` (do Ravenfield).
- `Flow/` `SceneFlowPatches` (prefix `SceneManager.OnSceneLoading`, botões solo/multiplayer), `WorldSession`.
- `Addons/` `AddonRegistry` (East Island `com.user.sp2.eastisland`, Classic Islands `rygar.sp2.island.*`).
- `server/` (Python) é da P2 em diante.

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
- P3 em diante: pendentes (ver plano).

## Fatos do jogo usados (verificados no decompile)
- Menu: `MainMenuUIScript.Start` carrega `Xml/MainMenu/MainMenuUI`; campo privado `_context` (WidgetContext);
  `fly-dialog-panel` tem os cards `btn btn-primary fly-button`; `OnCloseFlyDialogClicked(Widget)` fecha o diálogo.
- `SceneManager.OnSceneLoading(string)` (privado) roda em toda troca de cena, antes de copiar `CurrentMap.Name`.
  `LoadFlight(string returnScene = null, string selectedCraftId = "__editor__.xml")`.
- `UserInterface.CreateDialog<T>(path)`, `CreateMessageDialog(MessageDialogType.OkayCancel, msg, title, okay)`;
  `MessageDialogScript.OkayButtonText`, `UseDangerButtonStyle`.
- Juicy: `WidgetContext.CreateWidget(XElement, Widget parent, Stylesheet)`, `AnchorPreset.MiddleCenter` existe.

## Não testado / dúvidas abertas
- Posição do label "World: ..." (anchor BottomRight, position -55 135) pode colidir com o texto FLY.
- Se o diálogo de edição empilhado sobre a lista (ambos modais) se comporta bem.
- Se o sprite `Sprites/Menu/IconFlySolo` reaproveitado no card fica OK (talvez trocar por outro ícone).

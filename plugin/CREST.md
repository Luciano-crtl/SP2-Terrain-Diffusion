# Crest e a água acima do nível do mar (estudo para a P7)

Lido no decompile do jogo (`Game.dll`) e do Crest 5 (`WaveHarmonic.Crest*.dll`) em 09/12/2026. **Nada daqui foi
testado no jogo.** O objetivo é saber se lagos e rios acima do mar (onde hidroavião pousa e boia) cabem no que o jogo já
tem, antes de gerar hidrologia no servidor.

## Conclusão

Sim, pelo `LevelLodInput` do Crest, o mesmo componente que o jogo já usa nos próprios rios
(`CrestInputConfigurationScript` liga e desliga um `LevelLodInput` junto com `AnimatedWaves`/`Flow`/`Foam`). Uma malha
desenhada no LOD "Water Level" eleva a superfície da água onde cobre. A flutuação do avião passa a valer ali sem patch,
porque cada peça já pergunta ao Crest a altura da água:

- `PartScript.OnLateUpdate` chama `WaterQueryManager.QueryHeightDisplacement(bounds.center, ...)` a cada quadro.
  A peça está na água se `bounds.min.y <= FloatingOriginSeaLevel + deslocamento`.
- O deslocamento vem da `CollisionQueryJundroo`: altura da água no ponto − `WaterRenderer.SeaLevel`
  (`WaterHeightQueryFrame.ApplyQueryResults`).
- As consultas rodam depois do `AnimatedWavesLod` (`CollisionLayer.AfterAnimatedWaves`). O `AnimatedWavesLod` empacota
  o nível nos próprios dados (compute `_PackLevel`, só com `LevelLod.Enabled`). Então um lago a +500 m dá
  deslocamento +500 m, e o arrasto na água (`EstimateOfUnderwaterPercent`) segue.
- `BuoyantVehicleScript` (barcos) usa a mesma consulta.

Ainda exigem `GameWorld.SeaLevel` definido: o `TdMap` precisa manter o mar (já mantém).

## Como o nível funciona no Crest

- `LevelLod`: textura R16 ou R32 por cascata. É R16 (meia precisão) a menos que o `AnimatedWavesLod` esteja em
  `Precision`, e o `AnimatedWaves` padrão também é meia precisão (`R16G16B16A16_SFloat`). Por isso um nível de
  1024–2048 m é guardado em passos de 1 m, e de 2048–4096 m em passos de 2 m. No lago inteiro isso é um deslocamento
  constante, não tremido.
  Para a margem bater com o terreno, arredondar o nível do lago a um valor que a meia precisão representa (ou usar
  `Precision`, mais memória).
- `_BlurIterations = 4`: a borda do nível é borrada por alguns texels. A superfície desce do nível do lago até o mar
  numa rampa em volta da malha, e essa rampa tem de ficar sob o terreno. Por isso a malha do lago passa alguns texels
  da cascata mais grossa para dentro da margem (só onde a margem sobe), e a saída do rio precisa de malha própria.
- `LevelLodInput`:
  - modo padrão `Geometry`: `GeometryLodInputData.Draw` = `buffer.DrawMesh(_Geometry, transform.localToWorldMatrix,
    material)`, e o Y da malha é a altura da água;
  - outros modos: `Spline` (pacote `WaveHarmonic.Crest.Splines`: `Spline` + filhos `SplinePoint` com
    `RadiusMultiplier`, `LevelSplineLodInputData` com 6 subdivisões e `_Radius`), `Texture` e `Paint`;
  - `Blend` = Off (substitui o nível) em Geometry e Spline;
  - `FollowHorizontalMotion = true`;
  - `ReportHeight` informa a faixa de altura para o recorte das malhas da água (`WaterChunkRenderer` soma a faixa às
    bounds do chunk), então a superfície elevada não some por culling.
- Rios: o nível em `Spline` (ou uma faixa nossa em `Geometry`, que dá controle total da descida) mais um `FlowLodInput`
  (correnteza) e um `FoamLodInput` (espuma nas corredeiras). O jogo liga e desliga esses três pela qualidade da água.
- Escala: `WaterRenderer._ScaleRange` padrão (4, 256), `_Resolution` 384, LODs = 9 (água High) ou 7 com "Rivers and
  waves". A escala acompanha a altura do ponto de vista sobre a água, e com `LevelLod` ligado usa o `Terrain` sob a
  câmera (`Helpers.GetTerrainAtPosition`, e os nossos tiles são `Terrain`). Fora da última cascata não há dado de
  nível: lago longe demais aparece no nível do mar ou some. O alcance real precisa ser medido.

## O que o jogo faz com a configuração "Rivers and waves"

`CrestWaterConfigurationScript.ApplyQualitySettings`:
- ligada: `AnimatedWavesLod.Enabled = LevelLod.Enabled = true`, `LodLevels` 9 (água High) ou 7;
- desligada: os dois desligados e `LodLevels = 4`.

Sem `AnimatedWavesLod` não há onde empacotar o nível. **Com a opção desligada não existe água elevada**: o lago vira um
buraco seco e o avião não boia. Saídas possíveis:
- (a) avisar e pedir a opção ligada em mundos com lagos;
- (b) um postfix nesse método que mantém os dois LODs ligados quando o mundo tem água elevada (custo a medir);
- (c) desenhar os lagos como malha opaca sem física de água.

A preferida é (a) com (b) atrás de uma opção.

## O que continua preso ao nível do mar global

Usam `GameWorld.FloatingOriginSeaLevel` direto, sem consulta. Num lago elevado ficam errados (cosmético ou de jogo,
sem quebrar o voo). Dá para corrigir depois, com patches que troquem pela consulta.
- Respingo (`WaterSplashManager`: `position.y = SeaLevel`) e som da água (`AircraftScript`, `_waterAmbienceAudio`).
- Torpedos, projéteis de canhão que somem abaixo do mar, explosões na água, contramedidas.
- IA (`AiManagerScript`: mar + 1000 m), câmera fly-by (mar + 5 m), sombras (`DynamicShadowCascadesScript`).
- `Utility.GetTerrainOrSeaIntersection`: mira, pod de alvo.

## Bacias abaixo do nível do mar

O oceano do Crest é um plano infinito no nível do mar. O terreno o esconde em terra, mas numa depressão continental
abaixo de 0 m sem ligação com o mar ele aparece (hoje já é assim: toda depressão abaixo de 0 vira "mar"). A hidrologia
decide o que cada uma é:
- lago abaixo do mar: um `LevelLodInput` que **abaixa** o nível, como o Mar Morto;
- bacia seca: um `ClipLodInput` que recorta a superfície. Depende do `ClipLod` estar ligado na cena e do
  `DefaultClippingState`, que o jogo não mexe por código: ler no jogo.

## Plano do teste em jogo (antes da P7 no servidor)

1. **Medir** (log `[WATER]`, só leitura, uma vez por voo e na troca da opção): `WaterRenderer.SeaLevel`, `Scale`,
   `LodLevels`, `LevelLod.Enabled`, `ClipLod.Enabled` + `DefaultClippingState`, formato do `AnimatedWavesLod`,
   `AnimatedWavesLod.MaximumQueryCount`, e o tamanho de cada cascata no voo baixo e alto.
   Os membros entram no `CompatibilityCheck`.
2. **Lago de teste** no modo Test terrain:
   - bacia de 2 km escavada a +300 m, disco plano a +300 m com `LevelLodInput` em `Geometry`;
   - o disco é filho do `FloatingOriginScript.Instance.transform`, para andar com a origem flutuante;
   - conferir: superfície visível, hidroavião pousa e boia, a rampa de borda escondida sob a margem;
   - distância em que o lago some (5, 10, 20, 50 km);
   - custo de GPU (ms por quadro, com e sem o lago) e o efeito da meia precisão a +1500 m.
3. **Rio de teste**: faixa de 5 km descendo de +300 a +250 m (Geometry) + `FlowLodInput`. Conferir a correnteza
   empurrando o hidroavião e a transição rio → lago.
4. **Bacia seca abaixo do mar**: `ClipLodInput` (se o `ClipLod` estiver ligado) ou nível abaixado.
5. Repetir 2 com "Rivers and waves" desligado para escolher entre (a), (b) e (c).

Atalho grátis antes disso: pousar um hidroavião num rio das ilhas vanilla. Se boiar, o caminho do `LevelLodInput`
já funciona no jogo como ele é.

## O que o servidor da P7 precisa entregar

Por bloco (ou por região maior, porque bacias cruzam blocos):
- **lagos**: polígono da margem e nível (= altura de transbordo da bacia, do preenchimento de depressões); o terreno
  fica com o fundo abaixo e a margem acima do nível;
- **rios**: linha central, largura e altura da superfície ao longo dela (sempre descendo), vazão (para o fluxo e
  a espuma); o leito é escavado abaixo da superfície;
- **bacias abaixo do mar**: seca ou lago com nível.

A geologia nova entra aqui: `geology.LOG_PERMEABILITY` (infiltração) e `SOLUBLE` (carste: calcário e evaporitos com
menos rios de superfície).

O cliente transforma isso em malhas de nível (Geometry), entradas de fluxo e espuma, por perto do avião, com a
mesma árvore de LOD do `Streamer`. De longe basta a cascata mais grossa do Crest ou uma malha simples só visual.

## O que a P7 fez (09/12/2026, só compilado: nada disto foi visto no jogo)

- **Modo Texture em vez de Geometry.** O servidor grava por bloco o nível que o Crest deve usar em cada amostra
  (`blocks\v_bi_bj.f32`, 513² float32, m acima do mar; `.none` quando é só o mar): o nível da água onde há água, 0 no
  mar e, em terra seca, um pouco abaixo do chão (perto da água, quase o nível dela, para a interpolação não puxar a
  margem de rios estreitos para baixo). Um `LevelLodInput` por bloco, textura bilinear com os centros dos texels nas
  amostras: blocos vizinhos se sobrepõem em um texel e concordam na borda. Rios e lagos saem do mesmo input, sem
  polígonos nem linhas.
- O modo e os dados são internos no Crest (`LodInput._Mode`, `_Data`, `LodInputData._Input`): setados por reflection
  num componente novo de objeto inativo, antes do `Start`. Um input em modo Texture não tem faixa de altura própria
  para o recorte dos chunks da água: o input liga `OverrideHeight` e o `WaterStreamer` mantém o `HeightRange` em
  coordenadas Unity (segue a altura do mar com a origem flutuante).
- "Rivers and waves" desligada: só a saída (a), aviso no log. (b) e (c) não foram feitos.
- Bacias abaixo do mar: nível abaixado (h − 2) no mesmo input, sem `ClipLodInput`, e só dentro de `[Water] RadiusKm`.
- Lago de teste: uma mesa na ilha de teste com o lago a +300 m (`[Test terrain] Lake`), um input próprio.
- Falta: correnteza e espuma, água além do raio, e o que ainda usa o nível do mar global (seção acima).

## Rios estreitos (P8.1, 10/12/2026, só compilado)

- Um segundo arquivo de níveis por bloco, com todos os rios (`w_bi_bj.f32`), vira 4 `LevelLodInput` (um por tile de 30 m),
  desenhados por cima do input do bloco e ligados só com o tile: sobre o chão de 240 m o rio flutuaria.
- O `DepthLod` guarda a altura dos `Terrain` ativos (`IncludeTerrainHeight`) e acalma as ondas no raso; em 16 bits o fundo de
  um rio a 1000 m erra mais que a profundidade, então ele também vai para Precision.

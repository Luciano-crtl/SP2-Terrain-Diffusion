# Roteiro de testes no jogo — v1

Objetivo: ver no jogo, pela primeira vez, tudo o que até agora só foi compilado ou testado fora dele, e achar o que impede a
entrega. O roteiro não serve para julgar a beleza. Anote o que **quebra**, **trava**, **some**, **pula** ou **fica lento**.

São 7 rodadas de 20 a 40 minutos. Elas podem ser feitas em dias diferentes, mas sempre na ordem, porque as primeiras pegam
os erros que atrapalhariam as outras. Se uma rodada quebrar de um jeito que impeça seguir, pare e me mande os logs dela.

## Antes de cada rodada

1. Jogo: a cópia `C:\Geral\SP2_ALT`. A DLL fica só em `BepInEx\scripts`, nunca também em `plugins`.
2. Ajustes gráficos do jogo: anote o que está ligado. A água precisa de **"Rivers and waves" ligado** (a rodada 4 desliga
   de propósito num passo).
3. Outros mods: anote quais estão carregados. O Armor Fragments também usa a placa de vídeo; para as medições de FPS da
   rodada 6, o ideal é testar com e sem ele.
4. Feche o que ocupa a placa e não precisa (Opera com vídeo, Discord com aceleração). O gerador fica lento quando falta
   memória de vídeo; o painel avisa com `SLOW: graphics memory full`.
5. Abra o Gerenciador de Tarefas na aba Desempenho > GPU. Ele mostra a memória dedicada, usada na rodada 6.

## O que me mandar depois de cada rodada

Os arquivos são reescritos a cada vez que o jogo abre, então **copie-os antes de abrir o jogo de novo**:

- `C:\Geral\SP2_ALT\BepInEx\LogOutput.log` (o log do mod);
- `%USERPROFILE%\AppData\LocalLow\Jundroo\SimplePlanes 2\Player.log` (o do jogo, com erros da Unity);
- `C:\Geral\SP2_ALT\BepInEx\TerrainDiffusion\server.stderr.txt` (o do gerador, se existir);
- prints com o número do passo no nome (`R4-3.png`); para coisas que se mexem (água tremendo, chão pulando), um vídeo curto;
- a ficha da rodada, no fim deste arquivo: `ok`, `problema` (com uma frase) ou `não deu` em cada passo.

Ao ver um problema, anote **a hora** (o log tem a hora de cada linha) e **a posição**: o mapa (tecla M) mostra `x` e `z`
em km sob o cursor, e a seta é o avião.

---

## Rodada 1 — menu e mundo novo (~25 min)

Testa a primeira experiência de quem instala o mod: criar um mundo e esperar a geração.

1. Menu principal: o card **WORLDS** aparece? O texto "World: ..." no canto colide com o FLY?
2. Abra WORLDS > NEW WORLD. Confira se todas as seções aparecem e se nada sai cortado ou sobreposto: Basics, Island mods
   (add-ons), World shape, Ground detail, Tectonics & climate, Civilization. Ligue "TerrainSR (7.5 m ground)" e veja se "Valley
   gullies" aparece.
3. Crie o mundo **"Test V1"** com o modo **"Vanilla + procedural"**, os padrões e TerrainSR **desligado**. Marque no relógio
   quanto tempo leva até dar para voar. A tela deve mostrar o progresso (`planning rivers n/36`, blocos). Se não aparecer
   nada por mais de 30 s, anote.
4. Ao nascer: o avião está no chão, parado, sem cair nem explodir? O chão em volta está completo?
5. Volte ao menu, entre de novo no mesmo mundo e marque o tempo. Agora deve ser bem mais rápido, porque os blocos vêm do
   disco.
6. Na lista de mundos: edite o nome de um mundo, salve, apague um mundo de teste e confirme que o diálogo fecha.

No log, procure: `[COMPAT] n/n` sem itens faltando, `[PREGEN] ... ready`, `[FLOW] '<mundo>' starts at ...`,
`[GROUND] generated ground around the start`.

## Rodada 2 — voo e chão (~30 min, mundo "Test V1")

Testa o streaming do chão, as costuras entre tiles e as pausas.

1. Decole e suba devagar até ~3000 m. Ao longe aparecem furos, linhas pontilhadas, frestas com o céu atrás, ou degraus
   entre áreas mais nítidas e mais borradas?
2. Voe 5 minutos reto a ~300 m/s, a 500 m de altura. O chão chega a tempo ou aparece de repente perto? Há travadas
   (congelamentos curtos)? Conte mais ou menos quantas.
3. Voe baixo (50–100 m) sobre serras. O relevo parece natural? Há espinhos, buracos, paredes verticais ou faixas retas?
4. Pouse numa área plana, pare e decole. O chão pula sob o avião em algum momento? O avião treme ou afunda?
5. Voe até as ilhas do jogo (o modo Vanilla + procedural as mantém). A passagem do nosso chão para o mar em volta delas
   fica natural? O vento de encosta e as térmicas continuam funcionando perto das ilhas?
6. Saias: perto do horizonte, a parte de baixo das bordas dos tiles aparece como faixas de cor (cinza, preta, branca)?

No log: linhas `[STREAM] tiles ... hitches>16ms n (m in a garbage collection ...)` a cada 15 s.

## Rodada 3 — painel de voo e mapa (~25 min, mundo "Test V1")

1. Menu de voo (Esc): o botão **"Terrain Diffusion"** aparece? Abra o painel.
   - A imagem dos tiles em volta aparece e muda enquanto você voa?
   - O estado do gerador ("What the neural network is making") muda quando há chão novo sendo feito?
   - Mude as distâncias de detalhe. O chão muda na hora? "Default distances" volta ao padrão?
   - Seção Trees: desligar e religar árvores e capim funciona na hora?
2. Tecla **M**: o mapa abre por cima de tudo? A tecla M faz alguma outra coisa no jogo ao mesmo tempo?
   - Arrastar, a roda do mouse e o duplo clique movem só o mapa, não a câmera do jogo?
   - A seta do avião está no lugar certo e aponta para onde o avião vai?
   - Passe por todas as camadas: Satellite, Water, Basins, Biomes, Geology, Plates, Model input. Cada uma desenha algo, a
     legenda aparece e o texto sob o cursor (`x`, `z`, valor) atualiza?
   - Ao aproximar o zoom, o mapa fica mais nítido aos poucos sem ficar preto?
3. Botão direito no mapa, **"Teleport here"**:
   - em terra perto; em terra a 100+ km (área nunca gerada: quanto tempo leva?);
   - num lago e no mar (o avião deve ficar na água);
   - sobre as ilhas do jogo (só deve deixar "in the air").
   - Depois de cada teleporte: o chão em volta está pronto ao chegar? O avião cai, quica ou nasce dentro do chão?
4. **"Teleport here, in the air"** e **"Cancel the teleport"** no meio de um teleporte longo.
5. **"Center the map here"**.

No log: `[UI] flight panel opened`, `[MAP] opened on world ...`, `[MAP] teleport ...`, `[STREAM] n tiles built around ...`.

## Rodada 4 — água (~40 min, mundo "New World 2", que tem TerrainSR)

Use o mapa na camada **Water** para achar os lugares (o texto sob o cursor mostra vazão e lago).

1. **Lago alto** (acima do mar, longe da costa): teleporte, voe baixo e pouse um hidroavião.
   - A água encosta na margem, sem faixa seca nem degrau?
   - O nível treme ou pisca? O hidroavião boia?
   - A água aparece ao se aproximar ou some quando você está perto?
2. **Rio estreito** (vales em `x` −111..−107, `z` 96..100 km; também −119..−115 / 104..108 e −142..−138 / 92..96):
   - voe baixo: a água é contínua, sem buracos secos nem trechos boiando acima do chão?
   - as ondinhas descem o rio? há espuma nos trechos íngremes, nem demais nem de menos?
   - abaixo de ~300 m, em riacho de serra: aparecem pequenas quedas d'água com poço embaixo? a água falha nos degraus?
   - suba até ~2000 m: o rio some junto com o chão fino ou fica um rio flutuando?
3. **Rio grande** (na camada Water, um rio com mais de 500 m³/s sob o cursor): teleporte e pouse.
   - O rio é inteiro ao longo do curso, ou corta e reaparece? Há trincheiras retas profundas?
   - Ilhas e cor do fundo, se for largo (100 m ou mais).
4. **Costa e mar**: a praia e o mar continuam normais perto da foz de um rio?
5. Desligue **"Rivers and waves"** nas opções de água do jogo e volte ao voo. Deve aparecer um aviso `[WATER] the game's
   "Rivers and waves" water setting is off ...` e os rios estreitos viram fitas. Religue depois.

No log: `[WATER] Crest: ...`, `[WATER] inputs n (...)`, `[RIVERS] first narrow rivers ...`, `[CURRENT] current ...`.

## Rodada 5 — biomas, árvores e capim (~30 min, mundo "New World 2")

Teleporte com o mapa para cada lugar (`x`, `z` em km) e olhe de perto (50 m) e de longe (1 km):

| Lugar | x, z (km) | O que esperar |
|---|---|---|
| Floresta tropical | 0, 92 | mata fechada, bananeiras e samambaias embaixo, mangue na costa quente |
| Savana | −15, 138 | capim seco, árvores em guarda-chuva espalhadas, arbustos retorcidos |
| Taiga | 154, 15 | coníferas, chão de mata |
| Tundra e neve | 46, 15 | quase sem árvores, pedras, neve no alto |
| Semideserto | −61, 15 | chão nu, cactos e plantas do deserto, pedras |

Em cada lugar:
1. Há árvores enterradas, flutuando, pretas, brancas, azuladas ou piscando?
2. Ao se aproximar e se afastar, a troca de detalhe das árvores é suave ou elas estalam e mudam de forma?
3. O capim e as flores aparecem só perto (~300 m) e somem sem uma linha visível? Os juncos ficam na beira da água?
4. A textura do chão combina com o bioma e muda sem bordas retas?
5. Com o sol baixo, o chão brilha demais? A encosta virada ao sol é diferente da encosta virada para o outro lado?
6. No painel de voo, desligue as árvores e depois o capim, e anote o FPS de cada um.

No log: a linha `[TREES] n tree model(s) ...` deve listar todos os modelos. `no model ...` ou `no picture ...` indica que
faltou algum.

## Rodada 6 — desempenho (~30 min)

Serve para criar os níveis Baixo, Médio e Alto. Use **3 cenas fixas**, sempre do mesmo ponto, com o avião parado no chão e
a câmera para a mesma direção:

- **A**: floresta tropical (0, 92) no New World 2;
- **B**: o rio estreito (−109, 98) no New World 2, a 200 m de altura;
- **C**: o mundo "Test V1" (sem TerrainSR), em terra, a 1000 m de altura.

Em cada cena, anote o **FPS** e a **memória dedicada da GPU** (Gerenciador de Tarefas):

1. tudo no padrão;
2. Trees desligado (painel);
3. Grass desligado (painel);
4. `[Streaming] RiverGround = false` (no .cfg; vale na hora);
5. `[Current] Enabled = false`;
6. distâncias de detalhe na metade (painel);
7. com e sem o Armor Fragments, se possível.

Também: o FPS do menu principal com e sem o mod (`[General] Enabled = false`), porque houve uma suspeita antiga de queda já
no menu.

## Rodada 7 — robustez (~25 min)

1. Voo longo de 30 minutos no "Test V1", passando por áreas novas. Anote a memória do SimplePlanes 2 no Gerenciador de
   Tarefas no começo e no fim. Ela cresce sem parar?
2. Saia do voo para o menu e entre de novo 3 vezes. O FPS e a memória continuam iguais?
3. Troque de mundo (New World 2 -> Test V1 -> New World 2). O chão do mundo anterior aparece no novo por engano?
4. Feche o jogo **enquanto** um mundo novo está sendo gerado. No Gerenciador de Tarefas, o `python.exe` do gerador fecha
   sozinho em alguns segundos?
5. Abra o jogo de novo e entre num mundo. O gerador sobe de novo sem erro?
6. Voo comum no mapa do jogo, sem mundo gerado: o mod não deve fazer nada visível (nem chão, nem mapa, nem erros).

---

## Ficha

Preencha com `ok`, `problema: ...` ou `não deu: ...`.

```
Rodada 1  data:            mods carregados:
 1.1        1.2        1.3 (tempo até voar:     )     1.4        1.5 (tempo:     )     1.6
Rodada 2
 2.1        2.2 (travadas:     )     2.3        2.4        2.5        2.6
Rodada 3
 3.1        3.2        3.3 (tempo do teleporte longe:     )     3.4        3.5
Rodada 4
 4.1        4.2        4.3        4.4        4.5
Rodada 5
 tropical        savana        taiga        tundra        semideserto
 FPS com tudo:      sem árvores:      sem capim:
Rodada 6       FPS / memória GPU (GB)
            A            B            C
 padrão
 sem Trees
 sem Grass
 sem RiverGround
 sem Current
 distâncias /2
 sem Armor Fragments
 menu com mod:        menu sem mod:
Rodada 7
 7.1 (memória início:      fim:      )     7.2        7.3        7.4        7.5        7.6
```

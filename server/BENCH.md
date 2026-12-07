# P2 — Benchmark de backends (torch-DirectML × ONNX Runtime)

Medido em 07/12/2026 neste PC. Números brutos: `bench/bench_results.json`. Para refazer:

```
powershell -ExecutionPolicy Bypass -File server\setup.ps1 -Onnx download
server\.venv\Scripts\python.exe -I server\bench\bench_backends.py
```

## Máquina
Intel CC150 (8C/16T), 32 GB RAM, AMD Radeon RX 7600 (driver 32.0.32029.2010, **com undervolt/limite de potência
do usuário aplicado**), SSD SATA. Python 3.11.9, torch 2.4.1 + torch-directml 0.2.5, onnxruntime-directml 1.24.4.

## Método
- Seed 42, áreas de 512×512 px (30 m/px = 15,4 km). Área fria em (−4352, −4352): terra, 51–2117 m.
  (A origem (0,0) da seed 42 é oceano profundo, ruim para comparar.)
- Cada backend roda num processo novo; os arquivos do modelo são lidos antes para o cache do Windows
  (a carga mede o modelo, não o disco).
- Ordem: `cold` (primeira área após carregar), `adjacent_e` / `adjacent_s` (vizinhas, reaproveitam tiles),
  `far` (1500 km longe: tiles novos, GPU já aquecida). Todas com clima (`with_climate=True`).
- Tempo por etapa: tile coarse (20 passos de difusão), lote latente (1 passo, até 4 tiles 64×64),
  tile do decoder (512×512).
- Referência de precisão: torch-DML fp32 com `patch_for_dml`.
- Os modelos ONNX são a exportação oficial `xandergos/terrain-diffusion-30m-onnx@ad2df557` (2,28 GB, SHA-256
  conferido). O adaptador (`sp2td/backend_onnx.py`) troca só as 3 redes do `WorldPipeline`; o resto do pipeline
  é o mesmo código Python.

## Resultados (segundos)

| backend | carga | área fria | adjacente | longe (GPU quente) | VRAM | RAM pico |
|---|---|---|---|---|---|---|
| **ort-dml-fixed** (ORT DirectML, shapes fixos) | 10,2 | **4,01** | **1,05** | **3,35** | 3,7 GB | 4,4 GB |
| ort-dml (ORT DirectML, batch dinâmico) | 7,0 | 5,55 | 1,32 | 4,34 | 3,8 GB | 4,3 GB |
| torch-dml fp32 (referência) | 11,2 | 13,40 | 1,37 | 4,76 | **7,2 GB** | 2,9 GB |
| torch-dml fp16 | 61,1 | 14,02 | 2,30 | 8,01 | 7,1 GB | 1,9 GB |
| ort-cpu | 8,3 | 99,3 | 30,7 | 99,6 | — | 4,3 GB |
| *baseline anterior (torch-DML)* | *24,6* | *12,4* | *1,16* | — | | |

Por etapa, com a GPU quente (média, ms):

| backend | tile coarse | lote latente (4 tiles) | tile decoder 512² |
|---|---|---|---|
| ort-dml-fixed | 87 | 64 | 177 |
| ort-dml | 138 | 86 | 220 |
| torch-dml | 327 | 92 | 228 |
| torch-dml fp16 | 484 | 168 | 360 |
| ort-cpu | 1021 | 1804 | 5975 |

O que pesa na área fria do torch-DML é o primeiro tile coarse: 7,0 s (compilação dos shaders do DirectML na
primeira chamada). No ORT esse custo cai para 0,6–0,7 s.

## Precisão (elevação, diferença contra torch-DML fp32)

| comparação | fria | adj. leste | adj. sul | longe |
|---|---|---|---|---|
| ort-dml / ort-dml-fixed | máx 0,70 m (média 0,05) | máx 1,59 m (0,22) | máx 0,64 m (0,06) | máx 0,72 m (0,39) |
| ort-cpu | máx 0,71 m (0,05) | máx 1,60 m (0,22) | máx 0,63 m (0,06) | máx 0,72 m (0,39) |
| **ort-dml × ort-cpu** | **máx 0,01 m** | 0,03 m | 0,02 m | 0,01 m |
| torch-dml fp16 | máx 523 m (média 77) | 1603 m (557) | 553 m (79) | 1664 m (663) |
| torch-dml **sem patch_for_dml** | máx 3109 m (média 1613); a área inteira vira mar (−1243…−715 m em vez de 51…2117 m) | | | |

Leitura:
- ORT na GPU e ORT na CPU dão o mesmo terreno (≤ 3 cm). A diferença de ~0,7 m (1,6 m num ponto) contra o
  torch-DML é erro numérico do próprio torch-DML (a doc do Ravenfield já media 0,48 m dele contra a CPU).
  Ou seja, o ORT-DML é **mais fiel** que a referência.
- fp16 no torch-DML: terreno visivelmente diferente (centenas de metros) **e** mais lento. Descartado.
- Sem `patch_for_dml` o torch-DML gera lixo (tudo oceano), confirmando que o patch é obrigatório nesse backend.

## Recomendação
**Servidor ao vivo: ONNX Runtime DirectML com shapes fixos e pesos pré-dobrados, com o perfil de VRAM escolhido
automaticamente (`backend_onnx.load_profile(seed)`; nesta RX 7600 cai no perfil `high`).**
- 3,5× mais rápido na primeira área (3,8 s × 13,4 s), ~27% mais rápido em áreas vizinhas (1,00 s × 1,37 s),
  carga de 3 s (× 11 s).
- Usa **metade da VRAM** (3,7 GB × 7,2 GB de 8 GB). Isso importa muito, porque o SP2 vai dividir a GPU.
- Não precisa dos patches de DirectML nem de torch-directml (que prende o torch em 2.4.1). Abre o caminho para
  rodar dentro do jogo pelo ONNX Runtime em C#, como planejado.
- Fallback: ort-cpu dá o mesmo resultado, mas ~30 s por área vizinha. Só serve se a GPU falhar.

## Perfis de VRAM (`sp2td/profiles.py`)

**Pesos pré-dobrados.** A exportação ONNX oficial guarda cada peso duas vezes (uma cópia para o `ReduceL2`, outra
para o `Div`) e normaliza os pesos de novo a cada chamada. `backend_onnx.prepared_model(..., "folded")` roda o
constant folding básico do ONNX Runtime uma vez e guarda em `server/.cache/onnx/`: o base cai de 2030 para 1015 MB
(o mesmo tamanho do torch). O resultado é idêntico (mesma diferença de 0,70 m contra a referência), a sessão abre
em 3 s em vez de 8–10 s, e o tile coarse fica um pouco mais rápido. A VRAM não muda (o ORT já dobrava ao carregar).

**Para onde vai a VRAM** (uma sessão DirectML por rede, medida pelo contador do Windows):

| rede | pesos | ativações | total |
|---|---|---|---|
| coarse | 20 MB | 34 MB | ~54 MB |
| base, lote 4 | 988 MB | 515 MB | ~1,5 GB |
| base, lote 1 | 988 MB | 130 MB | ~1,1 GB |
| **decoder, tile 512** | 124 MB | **2,06 GB** | **~2,2 GB** |
| decoder, tile 256 | 123 MB | 0,52 GB | ~0,64 GB |

**Perfis** (escolha automática pela VRAM dedicada do adaptador 0 do DXGI, o mesmo que o DirectML usa):

| perfil | escolhido com | config | pico VRAM | fria | vizinha | diferença contra a referência |
|---|---|---|---|---|---|---|
| high | ≥ 7 GB | lote 4, decoder 512 | 3,7 GB | 3,83 s | 1,00 s | máx 0,7 m (= oficial) |
| medium | ≥ 5,5 GB | lote 1, decoder 512 | 3,3 GB | 4,32 s | 1,13 s | máx 0,7 m (mesmo terreno) |
| low | ≥ 3,5 GB | lote 2, decoder 256 | 1,9 GB | 2,94 s | 0,84 s | média 4–12 m, máx 64–94 m |
| cpu | resto | tudo na CPU | — | ~99 s | ~30 s | máx 0,7 m |

- `low` usa tiles de 256 px no decoder (como o mod de Minecraft). Isso muda o ruído do detalhe fino: as formas
  grandes são as mesmas, mas picos e vales pequenos mudam (até ~90 m em montanhas). Um mundo gerado em `low` não é
  idêntico ao mesmo mundo em `high`. Curiosamente é o mais rápido (o decoder 256 é bem mais leve).
- **fp16 foi testado e descartado**: com o base em fp16 o terreno muda 26–41 m em terra e ~115 m de média no
  oceano, e o decoder em fp16 ocupa a mesma VRAM de ativações (2,1 GB). A variante segue disponível
  (`prepared_model(..., "fp16")`) só para referência.
- Rodar o coarse na CPU economiza só ~50 MB; não entrou em nenhum perfil.
- Limites: o pico do servidor fica em torno de metade da placa, para sobrar VRAM para o jogo. Não foi medido em
  placas de 4 ou 6 GB de verdade: os números são desta RX 7600 com perfis menores.

## Impacto no SimplePlanes 2 (`bench/bench_game_impact.py`, perfil high)

SP2 aberto num voo em primeiro plano, frames registrados pelo PresentMon 2.6.1. 30 s com o servidor carregado e
parado, depois 60 s gerando áreas vizinhas de 512² sem pausa (o pior caso: um voo que sempre pede área nova).
Tensão da GPU no padrão, só com o underclock. Resultado: `bench/game_impact_high.json`.

| | jogo + servidor parado | jogo + servidor gerando |
|---|---|---|
| FPS médio | 52,0 | 58,3 |
| frame time mediano | 17,1 ms | 17,0 ms |
| p95 / p99 | 30,1 / 38,1 ms | 18,7 / 26,8 ms |
| frames > 33 ms | 20 | 3 |
| frames > 100 ms | 2 | 1 (121 ms) |
| área 512² gerada | — | 1,74 s em média (máx 2,7 s), 135 km²/s |

- **Sem impacto mensurável no jogo**: o frame time mediano ficou igual (~17 ms, o jogo está limitado a ~60 FPS).
  Os 30 s de referência tiveram mais engasgos que a fase gerando, então a diferença está dentro do ruído do
  próprio jogo.
- Com o jogo dividindo a GPU, a geração ficou ~75% mais lenta (1,74 s × 1,00 s por área vizinha), mas ainda
  sobra: 135 km²/s é uma faixa de 15 km de largura avançando ~9 km/s, muito acima de qualquer avião.
- **Rodada anterior descartada**: com o undervolt ainda ativo houve um timeout do driver (evento 4101) aos 8 s de
  geração, com o jogo travado 6,9 s. Com a tensão padrão não houve nenhum. Os 4 timeouts do dia foram todos com o
  undervolt; nenhum com a tensão padrão.

## Observações e não medido
- Durante a primeira rodada houve **2 timeouts do driver AMD (evento 4101)** que derrubaram torch-dml-nopatch e
  ort-dml dinâmico. Na repetição, logo depois, os dois rodaram sem nenhum timeout. Mais provável: instabilidade
  do undervolt recém-aplicado. Se acontecer no servidor ao vivo, o servidor precisa recriar a sessão ao receber
  "device removed".
- A rodada anterior (sem limitador de potência) desligou o PC; ver a conversa da sessão P2.
- O baseline de 24,6 s de carga provavelmente incluía leitura do disco/consulta ao Hugging Face; aqui os arquivos
  estavam em cache e `HF_HUB_OFFLINE=1`. Carga com disco frio: ORT-CPU levou 41 s numa vez (cache vazio).
- **Não medido:** perfis medium/low com o jogo aberto, placas reais de 4/6 GB, IO binding, lotes maiores que 4.
  Medir o impacto no jogo precisa do PresentMon (github.com/GameTechDev/PresentMon, assinado pela Intel), que não
  vem no repositório.

# Civilização: plano

Escrito em 30/12/2026. Nada disto está implementado. Os números vêm de uma bateria de testes feita só na CPU sobre um mundo salvo
(New World 1: 4 regiões, 246 × 246 km, e 43 blocos de 30 m). É um mundo e uma seed: use as porcentagens como indicação.

## 1. Objetivo

Povoados existem por um motivo, estradas ligam o que faz sentido ligar, e o aeroporto existe por causa da cidade.

- **Prioridade: aeroportos.** A civilização é calculada desde o início, mas só o aeroporto ganha modelos 3D primeiro.
- Só material do próprio jogo, sem arquivos externos.
- O mundo é infinito: cada decisão é função da seed e do lugar, nunca da ordem em que você voa.
- Os mundos salvos continuam. Só o chão em volta de cada aeroporto é refeito.

## 2. O que os testes mostraram

| Pergunta | Resposta | Efeito no plano |
|---|---|---|
| Há lugar para pista regional (1500 × 150 m)? | Com corte/aterro até 10 m: 6,9 % da terra. Com as duas cabeceiras livres: 1,1 %; com uma livre: 4,3 % | Aceitar pista de mão única; procurar em volta da cidade, não nela |
| A que distância? | Regional com as duas cabeceiras livres, até 10 m: 6,5 km (metade dos casos), 13 km (90 %) | Raio de busca de 15 km |
| E pista de terra (600 × 40 m)? | Até 6 m: 21 % da terra; a 0,5 km (metade), 2,2 km (90 %), sem exigir cabeceira livre | Quase todo povoado isolado pode ter uma |
| O mapa de 240 m basta para escolher? | Não. Ordena bem (os 5 % melhores contêm 99 % dos bons sítios regionais), mas erra a altura: 14 m na metade dos casos, 43 m em 10 % | A escolha final usa o chão de 30 m (seção 5) |
| Todas as funções aparecem? | Fazenda e madeira, sim. Comércio quase nunca (3 de 678), porque pedia rios grandes demais; mina, zero em 2 das 4 regiões | Regras relativas à região, pedreira além de mina (seção 4) |
| Dá para conhecer as cidades de longe? | Em 96–99 % das melhores células do mapa grosso (por chuva ou aridez) existe um bom sítio | Cidades saem do mapa grosso |
| Estradas em regiões vizinhas concordam? | Sim: passagens recalculadas saíram idênticas. Com 4 por trecho de divisa, o caminho fica 1,6 % mais caro (metade), 13 % (90 %); nenhum dos 190 pares falhou | Mesmo mecanismo dos rios, 4 candidatas por trecho |
| Custo | 1,3 a 2,4 s de CPU por região para as estradas; nada de GPU | Cabe no planejamento atual |
| Testes atuais do servidor | 79 de 79 passaram | Base limpa |

Imagens: [povoados e estradas do teste](civ/map_regions.jpg) e [sítios de pista num bloco](civ/map_runways.jpg). O protótipo marca pontos demais; o plano
usa cerca de um terço.

**Segunda medição (30/12), com faixa nivelada mais estreita e pistas menores.** Parte dos 149 pontos bons para povoado, nos 43 blocos, que acha um sítio com pelo
menos uma cabeceira livre a até 5 / 10 / 15 km:

| Pista | Corte até | Centros possíveis na terra | 5 / 10 / 15 km |
|---|---|---|---|
| 1500 m | 10 m | 5,7 % | 69 / 89 / 100 % |
| 1500 m | 20 m | 14,6 % | 89 / 99 / 100 % |
| 900 m | 10 m | 11,9 % | 91 / 100 / 100 % |
| 600 m, terra | 6 m | 13,3 % | 91 / 99 / 100 % |
| 450 m, montanha (até 10 %) | 6 m | 22,0 % | 98 / 100 / 100 % |

O limite de fato é o morro na aproximação, não o chão. Estes números valem para a tabela da seção 5.

**Peças do jogo**
- Existe um aeroporto quase pronto (`runwaytarpley`), mas a pista é uma peça única de 2,5 km. Lugar plano desse tamanho é muito mais raro, e a pista não
  acompanha o terreno. Por isso **a pista será malha nossa, com os materiais do jogo**, e os prédios serão os do jogo.
- Há hangares pequenos (Daland, 16 a 26 m), hangares grandes, torres de 36 e 81 m, terminal, posto de combustível, bombeiros, radar, biruta e luzes de
  aproximação (PAPI).
- Não há casas de vila prontas, mas o jogo tem um **gerador de prédios** (`BuildingScript`: andares, colunas, estilo e perfil do telhado). Com ele dá para
  tentar casas pequenas e prédios. Foi lido no código, não testado.

## 3. Como tudo se encaixa

```
mapa grosso (7,68 km)      -> cidades e ligações entre cidades (conhecidas de longe)
plano da região (123 km)   -> vilas, funções, estradas, aeroportos (depois dos rios, só CPU)
chão de 30 m da região     -> qualidade de pista, altura e direção exatas
bloco de 30 m / chão fino  -> terreno aplainado
plugin                     -> pista, prédios, luzes, mapa, locais de decolagem
```

Módulos novos no servidor: `sp2td/civ/` com `fields.py` (recursos), `settle.py` (povoados), `links.py` (estradas), `airfields.py` (aeroportos), `names.py`,
`store.py` (arquivos `civ/<versão>/`). As contas de terreno plano, várzea, água e fertilidade, os custos de estrada e as curvas suaves vêm do mod do Ravenfield, reescritas
para regiões.

### Concordância entre regiões
- **Cidades:** uma célula grossa vira cidade se tiver a maior nota num raio de 6 células (46 km). A nota só usa valores iguais dos dois lados (altura média,
  chuva, temperatura, costa, nunca a vazão nem o p5). Qualquer região chega à mesma lista.
- **Vilas:** a região é dividida em quadrados de 7,68 km, que cabem inteiros nela. Cada um tem no máximo um povoado, a pelo menos 1 km da sua borda, então
  dois povoados nunca ficam a menos de 2 km, mesmo em regiões diferentes.
- **Estradas:** só estradas entre cidades cruzam divisas. A lista de ligações sai do mapa grosso; o ponto exato é calculado numa faixa dos dois lados, só com o
  chão de 240 m e os rios já fixados na divisa. O teste usou os rios já planejados dos dois lados; **esta versão ainda precisa ser testada**.
- **Aeroportos:** a pista e a área aplainada ficam inteiras dentro da região, a pelo menos 3,9 km da borda (a aproximação de 3 km cabe na região).

## 4. Povoados

### Recursos (grade de 240 m)
| Recurso | De onde vem |
|---|---|
| Água doce | rios (`q`) e lagos do plano; seco = acima da várzea |
| Solo fértil | clima (`biomes.growth`), declive baixo, um pouco mais junto de rios |
| Madeira | bioma de mata na região em volta |
| Minério | rocha vulcânica, plutônica ou metamórfica perto de encosta, mais forte junto de bordas de placa |
| Pedra e carvão | arenito, calcário e rocha sedimentar perto de encosta (pedreira) |
| Pesca e porto | costa abrigada: 55 a 85 % de terra num raio de 2,5 km |
| Travessia | foz, confluência ou trecho estreito de rio |

### Função
Cada recurso é comparado com o que é comum **naquela região**, não com um valor fixo. Assim a foz mais importante de uma região seca ainda vira ponto de comércio.
A função é a do recurso mais acima do normal: agrícola, pesqueiro, madeireiro, mineiro, pedreira ou comercial. Sem recurso claro, não há povoado, exceto como
parada de estrada em deserto (a cada ~40 km).

### Tamanho
| Nível | Raio reservado | Por região | População (só para o texto) |
|---|---|---|---|
| Cidade | 1,2 km | 1 a 4 | 20 a 200 mil |
| Cidade pequena | 600 m | 5 a 10 | 2 a 20 mil |
| Vila | 250 m | 30 a 60 | 100 a 2 mil |

A cidade ocupa o melhor sítio fino da sua célula. Uma vila sobe para cidade pequena quando está num cruzamento de estradas, num porto ou soma dois recursos.

### Nomes
Montados pela seed a partir de sílabas nossas, com um "sotaque" por área de ~400 km e termos do lugar (foz, serra, porto). Sem nomes repetidos em 150 km.

## 5. Aeroportos

### Quem pede
| Tipo | Pista | Corte/aterro | Quem recebe |
|---|---|---|---|
| Regional | 1500 × 30 m, asfalto, luzes; 1200 m se não couber | até 20 m | toda cidade; cidade pequena a mais de 40 km de outra regional |
| Local | 900 × 23 m, asfalto, até 2 % | até 10 m | cidades pequenas, portos |
| Terra | 600 × 18 m, até 4 % | até 6 m | vila isolada (estrada longa ou sem estrada), fazendas |
| Montanha | 450 × 15 m, até 10 %, pousa subindo e decola descendo | até 6 m | mina ou vila de serra onde a de terra não cabe |

Meta: 8 a 12 por região só de terra (123 × 123 km), densidade parecida com a do Brasil (um a cada ~1.600 km²).

"Airports" no menu multiplica esses limites: 0 = nenhum, 2 = o dobro de pedidos aceitos.

### Onde fica
Entre 2 e 15 km do centro, fora da área reservada de qualquer povoado. Menor soma de:
- corte e aterro, dentro do limite do tipo;
- obstáculos na aproximação: rampa livre de 1:30 por 3 km (local 1:25, terra e montanha 1:20). Uma cabeceira livre basta: vira **pista de mão única**, com aviso no mapa;
- ângulo com o vento predominante;
- distância da cidade e da estrada;
- eixo da pista apontando para a cidade (evitar).

Proibido: rio, lago ou mar na área, menos de 300 m de um rio, várzea. Se nada servir, tenta o tipo menor; se ainda não servir, a cidade fica sem.

### Como saber a altura certa
O plano de rios já calcula o chão de 30 m da região inteira e guarda só o fundo dos vales. Nesse momento o servidor passa também a **avaliar pistas** e a guardar,
por ponto a cada 480 m, a melhor direção, a altura, a inclinação e o corte. São poucos dados e nenhuma passada extra na placa em mundos novos. Assim o aeroporto fica
decidido antes de qualquer bloco existir, e a ordem do voo não importa.

Em mundos salvos esse chão precisa ser recalculado uma vez, em segundo plano, 16 pedaços por região, na placa de vídeo. Até lá a região não mostra aeroportos.

### Terreno
- Perfil da pista: linha com inclinação até 1,5 % (os outros tipos, conforme a tabela), nivelada na largura; faixa plana de 80 m e pátio de até 250 × 150 m ao lado.
- Talude até o terreno natural de no máximo 1:4.
- Aplicado no fim do bloco de 30 m, depois da rocha e dos rios, e de novo no chão de 7,5 m, para o TerrainSR não ondular a pista.
- Mundos salvos: só os blocos tocados são reescritos, e o chão fino deles é refeito. O `GENERATOR` não muda.

### O que se vê
- Pista, taxiway e pátio: malha nossa com colisão, 2 cm acima do chão, pintura e números da cabeceira conforme o rumo.
- Prédios por tipo: regional = torre, terminal, 2 a 4 hangares, combustível, bombeiros; local = hangares de Daland e combustível; terra = um hangar e a biruta.
- Luzes de pista e PAPI à noite.
- Árvores, capim e pedras não nascem na área aplainada.
- Aparecem com o chão de 30 m do lugar (até ~6 km por padrão). De mais longe, só um farol à noite e a marca no mapa.

### No jogo
- Um **local de decolagem** por cabeceira útil, até 12 aeroportos mais próximos do início, em mundos "Procedural only". Lido no código: locais desse tipo não são
  gravados nas configurações do jogador.
- Em mundos com as ilhas originais, o caminho é o mapa: clicar no aeroporto e **teleportar para a cabeceira** ou para a **aproximação final** (5 km, 300 m).
- Mapa (M): ícones por tipo; ao clicar, nome, altitude, comprimento, rumo, vento e mão única.

## 6. Estradas
- **Agora (invisíveis no terreno):** traçado de 240 m, desenhado no mapa; define cruzamentos, isolamento e o ponto de acesso do aeroporto.
- Cidade a cidade: só vizinhas diretas (sem outra cidade no meio), até 150 km. Vila à rede: caminho mais barato até a estrada mais próxima. Estrada usada fica mais
  barata, então as novas se juntam a ela.
- No teste, uma ligação típica tem 55 km, sobe até 8 % em 90 % do trajeto e encontra ~6 rios, quase todos com menos de 30 m. São muitas pontes: o custo de
  atravessar precisa subir, para a estrada acompanhar o vale.
- **Depois:** leito no terreno de 30 m, pontes e asfalto.

## 7. Etapas

Cada etapa termina com os testes do servidor, um commit local e uma versão que dá para jogar.

### C1. Plano da civilização no mapa
Recursos, povoados, funções, nomes, ligações, pedidos de aeroporto. Camada **"Civilization"** no mapa e dados sob o cursor. Nada muda no terreno.
- Pronto quando: mesma seed = mesmo plano em qualquer ordem; regiões vizinhas concordam; pelo menos 4 funções em cada região com terra; nenhum povoado na água;
  até 5 s de CPU por região.
- **Sua decisão:** olhar o mapa e dizer se o mundo faz sentido.

- **Feita em 30/12/2026** (servidor testado; no jogo ainda não vista). Imagens: `civ/c1_near.png`, `civ/c1_far.png`. Diferenças do plano: toda divisa de terra sem estrada
  de cidade ganha uma estrada vicinal, e as cidades vistas de longe usam só o mapa grosso.

### C2. Mostruário das peças
Botão no painel de voo, como o das plantas: pista de teste, prédios de aeroporto e 6 prédios do `BuildingScript`, com colisão. Pode andar junto com a C1.
- Pronto quando: cada peça listada carrega longe das ilhas, com material certo, e o log diz quais falharam.
- Feito e testado no jogo pelo autoteste em 30/12/2026: 23 peças e 6 prédios sem falhas. Peças em `Civil/GamePieces.cs`. Falta voar à mão (decolar e pousar).

### C3. Sítio e terreno do aeroporto
Avaliação de pistas, escolha final, terreno aplainado nos blocos e no chão fino, mundos salvos.
- Pronto quando: a pista não passa de 5 cm do perfil planejado em 30 e 7,5 m; emendas entre blocos iguais; blocos sem aeroporto idênticos byte a byte.
- Feita em 30/12/2026 (servidor com o modelo; no jogo pelo autoteste, sem decolar nem pousar). Código: `civ/airfields.py`, `Civil/Airfields.cs`. Diferenças do plano: em vez de notas, cada região
  guarda o chão de 30 m em média de 60 m (~5 MB); os blocos nunca esperam o aeroporto, são aplainados depois, e o chão gerado fica guardado em `o_bi_bj.f32`.

### C4. Aeroporto completo
Pista, prédios, luzes, locais de decolagem, mapa e teleporte.
- Pronto quando: decolar, pousar e taxiar sem salto; custo por aeroporto medido em FPS; F6 e troca de mundo sem sobras.
- **Primeira versão para os testers.**

### C5. Estradas e pontes
- **C5a, traçado:** a rota de 240 m é refeita no chão de 60 m/30 m dentro de um corredor, em curvas; até 8 % (principal) e 12 % (vicinal) de subida, um pouco mais onde a
  alternativa é um corte fundo; longe dos aeroportos. Na divisa entre regiões a estrada cruza em linha reta, na altura do chão, então os dois lados batem.
- **C5b, leito e estrada no jogo:** o chão é aplainado como nos aeroportos (mundos salvos também); principal de 8 m em asfalto pintado, vicinal de 5 m em terra. Onde a margem de um
  rio fica mais alta que o plano, a estrada passa por cima dela; onde o chão some embaixo, vira um tabuleiro simples.
- **C5c, feita em 30/12/2026:** pontes com guarda-corpo e pilares, cruzamentos, estrada até o pátio dos aeroportos. Onde o aterro passaria de 18 m a estrada vira ponte. Testada no jogo sem e com
  TerrainSR e com o chão grosseiro do preset Low. Rios muito largos ficam sem ponte.

### C6. Vilas, cidades e campos
- **C6a, traçado das vilas e cidades pequenas (servidor):** a vila fica na estrada que já chega ao lugar (até 1,1 km dele; testa até 5 pontos e fica com o que comporta mais casas). Ruelas saem da
  estrada, as casas ficam dos dois lados. A função dá a forma: fazendas soltas com celeiro, pesca com uma rua até a água, mina com fileiras iguais perto da encosta, parada de estrada numa fila só. Cidade
  pequena ganha mais ruas, ligadas por trás. Nada em encosta forte, várzea, beira de rio encaixado, divisa de região ou perto de aeroporto.
- O chão da vila vira uma superfície suave só debaixo dos lotes; cada casa fica sobre uma base. As ruas são estradas do tipo "street".
- **C6a, traçado das cidades grandes:** malha de ruas largas que segue a estrada principal e o relevo, com pontes sobre rios estreitos. Centro com prédios altos, depois fileiras de 2 a 5 andares, casas na
  borda, galpões na saída (do lado do aeroporto, quando há). Só entram ruas ligadas à malha. Onde não cabe, a cidade fica pequena: Moorheim, num fiorde, tem 94 prédios.
- Os rios são previstos como os blocos vão desenhá-los (a escavação dos blocos roda no chão de 60 m), porque dentro do bloco o curso real se afasta até 1 km das células do plano.
- **C6b, casas e prédios no jogo:** malhas próprias com as texturas de prédio do jogo, juntas por quadrado de 240 m. Até 1,5 km têm janelas, portas, degraus, sombra e colisão; até 6 km são formas simples
  da mesma cor. O estilo segue o clima e a função da vila. O piso fica 20 cm acima do chão mais alto sob a casa, com uma base até o mais baixo; onde o desnível é grande demais ou há água, a casa não
  aparece. A colisão de um prédio espera o avião sair de cima dele.
- **C6c, fazendas:** onde o solo, o clima e o acesso são bons, não só em volta das vilas. Perto delas, sítios pequenos de várias culturas; o resto são propriedades gigantes de uma só cultura ou de gado,
  em faixas ao longo das estradas. Das estradas saem ramais de terra em espinha de peixe e, deles, trilhas; várias não levam a cidade nenhuma. Cada propriedade cresce a partir da sua frente na estrada e
  disputa o terreno com as vizinhas, daí campos irregulares; em planícies secas e abertas a divisão é por régua (quadrados de 800 m para norte e leste, com círculos de irrigação). 16 culturas e pastagens
  escolhidas por temperatura, chuva e inclinação. No mapa: camada Civilization. No mundo: controle "Farms".
- **C6d, vilas e cidades vivas:** calçadas com meio-fio, faixas de pedestre nos cruzamentos, postes de luz nas cidades e postes de madeira com fios nas vilas, árvores nas avenidas. Quintais com cercas,
  hortas e galpões; praças com feira, bancos e estátua; parques com caminhos e chafariz; campos de futebol, parquinhos, cemitérios, caixas-d'água. Pátios com o que o lugar produz: toras, brita, fardos,
  caixotes. Modelos do jogo que não eram usados: posto de combustível, oito fábricas e galpões, prédios em obras, guindaste de torre, estacionamento, silos, tanques, chaminés, torre de mina, farol,
  contêineres. Fumaça levada pelo vento. À noite: janelas e vitrines acesas, postes e lampiões que iluminam o chão e as fachadas; as janelas apagam uma a uma ao longo
  da noite, umas poucas nunca, e cada noite sorteia outras janelas e outros horários.
  No centro das cidades de 50 mil habitantes ou mais, algumas torres de 15 a 26 andares em camadas (base larga, corpo mais estreito e às vezes um topo menor), uma a cada 16 mil habitantes, nunca lado a lado
  e abaixo das rampas de aproximação dos aeroportos; um terço dos outros prédios de 8 andares ou mais tem os últimos recuados. Sem pessoas, carros nem aviões.
- **C6e, instalações fora das vilas e cidades (plano):** usa os modelos do jogo que sobraram. Todos foram carregados e fotografados fora das ilhas deles (81 de 81 desenham; 17 vêm sem colisão e ganham
  uma nossa). Sem pessoas, carros, trens nem aviões.

  | Lugar | Quantos | Onde | Peças |
  |---|---|---|---|
  | Usina nuclear | no máximo 1 por região (123 km) | rio de mais de 50 m³/s ou costa, a 15–50 km de uma cidade | torre de resfriamento (142 m de largura, 178 m de altura), cúpula, casa de turbinas, chaminé, guarita |
  | Usina a carvão | 0–2 | perto de mina ou porto, com rio | caldeira, filtros, silo e esteira de carvão (248 m), chaminés de 95 e 150 m |
  | Parque eólico | 1–4, de 6 a 20 torres | cristas e planícies com vento, longe de aeroporto | turbina de 183 m |
  | Refinaria | 0–1 | costa ou rio grande perto de cidade | seis galpões, colunas, fornos, tanques de 17 a 90 m, esferas de gás, tubulações de 162 e 175 m, tochas |
  | Campo de petróleo | 0–3 | rocha sedimentar, longe de vilas | 10 a 40 bombas em malha frouxa, tanques |
  | Mina a céu aberto | 1–3 | rocha e relevo certos, perto de vila de mineração | cava em degraus no terreno, torre do poço, galpões, montes |
  | Torres de vigia, antenas, faróis | vários | cristas com mata; morros perto de cidade; cabos | torre de vigia, antena de 124 m, faróis |
  | Postos na estrada | a cada 40–80 km de estrada principal | trechos retos e planos | posto, pátio, galpão |
  | Redes de energia | usinas até cidades | corredor em linha reta, sem casas | postes e torres próprios, com fios |
  | Aeroportos | regionais e locais | dentro da área já aplainada, fora das superfícies livres | tanques de combustível, guarita, cerca, quartéis da 2ª guerra nos antigos |
  | Pontes e aquedutos | vãos grandes, vilas em clima seco | onde a estrada já faz ponte | pontes suspensas e em arco do jogo, arcos de pedra |
  | Portos | cidades na costa ou em rio largo | margem com fundo suficiente | cais, guindastes de 122 m, contêineres, tanques, píeres |

  Ordem, cada uma jogável sozinha:
  1. **Escolha dos lugares** (servidor, só CPU): notas por recurso, como nas vilas e fazendas; saem antes das fazendas, para não cair em cima de campos. Camada Civilization mostra os símbolos e nomes.
  2. **Terreno e acesso:** pátios planos ou em degraus com o mesmo cálculo dos aeroportos e uma estrada até a rede.
  3. **Energia, indústria e minas:** peças no lugar, luzes, fumaça e tochas. Reaproveita o que a C6d fez para colocar modelos.
  4. **Estradas e aeroportos:** postos, torres, redes de energia, pontes do jogo, complementos dos aeroportos.
  5. **Portos** (era a C7): cais no contorno real da margem. É a parte mais incerta, porque a costa a 30 m é irregular e o fundo perto dela é raso.

  Cuidados: nada alto dentro das superfícies livres dos aeroportos; peças grandes visíveis de mais longe do que as casas (torre de resfriamento a 20 km), mas poucas por vez; medir o custo de cada família no
  autoteste. Dúvida a medir antes: as peças de ponte do jogo têm comprimento fixo, então só servem onde o vão coincide ou se repete.
- Limites da primeira versão: sem carros nem pessoas, sem interiores, cidades menores que a população delas.

### C7. Portos
Entraram na C6e, como última parte.

## 8. Bateria de testes (subagente Sonnet 5.6)

Eu implemento; o subagente testa sem poder alterar o código do mod, e eu confiro os números antes de dizer que algo passou.

| Quando | O que ele faz | Usa |
|---|---|---|
| C1 | 3 seeds, regiões em ordens diferentes, vizinhas, funções, distâncias, tempo; mapas em imagem | CPU |
| C3 | perfil da pista, emendas, blocos intocados, mundo salvo copiado, rios perto | CPU |
| C3 | mundo novo do zero, uma rodada curta | placa de vídeo |
| C2, C4 | abre o SP2_ALT, mostruário, mapa, teleporte à cabeceira, capturas, log | jogo, pelo mouse virtual |
| Todas | testes do servidor e compilação do plugin | CPU |

Limites:
- O controle do jogo pelo mouse virtual **ainda não foi provado**. Precisa do PC ligado e desbloqueado.
- Pouso, sensação da pista e fluidez dependem de você.
- Com você fora, nada pesado na placa de vídeo: este PC já desligou nessas horas.
- Os testes usam uma cópia do mundo, nunca os seus.

## 9. Compatibilidade
- Hoje mexer em "Airports", "Roads" ou "Villages" manda refazer o mundo inteiro, embora eles não façam nada. Os três saem da chave de geração; o valor antigo de cada
  mundo fica congelado nela, para nenhum mundo salvo ser refeito.
- A civilização ganha versão própria (`civ/<versão>`). Mudar uma regra refaz o plano e os blocos com aeroporto, não o mundo.
- API do servidor sobe de 14 para 15: `/civ?world&u&v` (povoados, estradas, aeroportos), camada `civ` no mapa.

## 10. Riscos
| Risco | Saída |
|---|---|
| Prédio do jogo não funciona fora da ilha (portas em rede, peças quebráveis) | C2 vem antes da C4; peça problemática é trocada, ou usada só a malha |
| Passagem de estrada sem os rios já planejados discorda ou piora | medir na C1; na pior hipótese, a estrada para na divisa até a vizinha existir |
| Mundo novo demora mais | avaliação de pistas roda na CPU, fora da fila da placa; limite de +10 % |
| Aeroporto cai onde o jogador já construiu ou pousou | reescrita só quando o bloco não está à vista |
| Muitos objetos | um aeroporto detalhado por vez, malhas juntas por material |

## 11. Defeitos antigos encontrados
- No mapa grosso, 42 células dos quatro ladrilhos salvos têm o ponto baixo (p5) entre −9 e −25 km. Causa: o ajuste de relevo multiplica a diferença por até 5 sem limite
  (`pipeline.relief_coarse`). Pode afetar níveis de lagos. Corrigir muda o terreno de todos os mundos, então fica para uma troca de `GENERATOR`; a civilização não
  usa esse valor.
- Ao sair do voo, um pedaço de chão já apagado gera um erro único no log (`TerrainLook.SetSnow`). Inofensivo; corrigir junto com a C1.

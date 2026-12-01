# 007 Tomorrow Never Dies PC — bugs, melhorias e como foram feitas

Atualizado em 29/11/2026. Os próximos objetivos estão em `ROADMAP.md`. Cada passo que funciona vira um commit no git (`git log` mostra o histórico).

## Como abrir cada versão

| Onde | O que é |
|---|---|
| `007TomorrowNeverDies(launcher)\tomorrowneverdies.exe` | Versão estável: 20 fps nativo, sem as mudanças experimentais de 240 Hz. As chaves ficam no `launch.cfg` ao lado do exe. |
| `bin\Release\net10.0\tomorrowneverdies.exe` | Versão de desenvolvimento, com o 240 Hz em andamento. |
| `bin\Release\net10.0\BACKUP_estavel_20fps.bat` | Mesmo modo da pasta launcher, a partir do build de desenvolvimento. |
| `bin\Release\net10.0\BACKUP_240hz_inicio.bat` | 240 Hz só com a interpolação pela tela do começo (tinha a distorção ao girar a câmera). |
| `bin\Release\net10.0\TESTE_*.bat` | Testes de isolamento: sem subpixel, sem perspectiva, e os dois juntos. |

O `launch.cfg` aceita linhas `CHAVE=VALOR`, lidas antes de o jogo iniciar. As chaves da tabela "Chaves de ambiente" no fim deste arquivo podem ir nele.

## Bugs corrigidos

### Widescreen 16:9 (fase 05 confirmada)

| Bug | Causa | Solução |
|---|---|---|
| Laterais vazias ou cortadas em 16:9 | O jogo descarta tudo fora da largura 4:3 | Espaço largo (`WideSpace`): o centro de projeção é deslocado e a largura da tela é ampliada só durante as rotinas que testam visibilidade |
| Chão em dente de serra nas laterais | O projetor de terreno marca como "fora da tela" os vértices além do 4:3 | Pós-gancho no projetor de terreno, na grade de subdivisão e no descarte de quads (`WideTerrain`) |
| Árvores laterais sumindo | O culling usa o centro do objeto contra a tela 4:3 | `WideCull.RestoreByCenter` |
| Objetos próximos cortados na borda do antigo 4:3 | Rotinas da libgs que dividem polígonos próximos recortam contra a largura 4:3 | Gancho `ClipEnter`/`ClipExit` alarga o retângulo de recorte |
| Quadrado preto à direita na apresentação | Um vértice do domo do céu saturado (>1023) era marcado como erro | `Gte.SatX` não marca a flag quando há deslocamento de widescreen |
| Piscada colorida no fim do loading | Alvo de renderização criado no espaço 4:3 do menu | Recriado ao trocar de espaço; tela preta até o 3D começar |
| Caixa do objetivo estreita | Largura fixa em 4:3 | Pré-gancho na função que abre a caixa |
| Faixas de cinema não esticavam | Retângulos de largura 320/512 | Tratados como 2D e esticados até as margens |

### Abertura em círculo (íris)

| Bug | Causa | Solução |
|---|---|---|
| "V" e frestas na máscara preta | A máscara é um leque de triângulos, e em resolução alta frestas menores que 1 pixel aparecem | Triângulos grandes de mesma profundidade são desenhados como 2D (`IsFlatScreenFan`) |
| "V" voltando quando um canto não achava profundidade | A regra exigia os 3 cantos com 3D | Basta um canto com 3D |
| Dois vãos minúsculos à esquerda (também a 20 fps, só visíveis em 1080p, por 2 quadros) | Junções em T entre triângulos da máscara; os pedaços menores que 120 px perto da borda não eram reconhecidos; no modo estável a profundidade não era achada nos quadros da metade de baixo da VRAM | Cantos fora da tela empurrados 3 px para fora, os demais ¾ px; pedaços menores reconhecidos quando têm um canto fora da tela e dois cantos 3D na mesma profundidade; no modo antigo (`TND_LEGACY_ANCHORS`) a busca na metade de baixo da VRAM serve só para reconhecer a máscara; os outros vértices dessa metade ficam na posição inteira (dar subpixel a eles faz o cenário inteiro tremer). Verificado capturando a 1920x1080 |

### 240 Hz (interpolação)

| Bug | Causa | Solução |
|---|---|---|
| Parecia 60 fps mesmo a 240 | Quase nenhum triângulo interpolava | Pareamento de triângulos pela aparência (`ScreenMatcher`) |
| Buracos no cenário ao girar | Triângulos sem par ficavam parados | Campo de movimento por região e, depois, reprojeção 3D |
| Barras de cinema e casa do fundo piscando | O jogo desenha em duas metades da VRAM | Compensação da metade da VRAM |
| Distorção ao girar a câmera | A rotação da câmera não era compensada; depois, duas câmeras diferentes na mesma imagem | Rotação da câmera tirada dos registros do quadro (`UseWorldCamera`) |
| Bond despedaçado e com pernas trocadas | Interpolação 3D antiga e pares com sósias | Pose por membro e, para personagens, movimento como peça única: a pose fica nos 20 fps do jogo e a posição a 240 Hz, como em frame generation |
| Medkit do HUD achatado ao girar | O HUD era tratado como cenário | O que não se moveu em relação à câmera fica exatamente como o jogo desenhou |
| Frestas no chão e no céu | Vértice compartilhado recebia movimentos diferentes | O movimento de cada vértice depende só dele mesmo |
| Neve virando riscos | Flocos esticados | Partículas minúsculas se movem como uma peça |
| Bordas do chão aparecendo no giro | O jogo descarta o que estava fora da tela no quadro lógico anterior | Margem extra de desenho dobrada (`CullMargin.OverscanDivisor` 3) |
| Metade dos triângulos sem profundidade 3D | No quadro da metade de baixo da VRAM o jogo soma 240 ao Y; o terreno é projetado antes do flip | Busca com o deslocamento de 240 e uma terceira geração de projeções |
| Céu "fervendo" e quadriculado | Dithering do PS1 ampliado 5x | `display.dithering` = false no settings |
| Folhagem e montanha cintilando de longe | Sem mipmap | Média dos texels cobertos pelo pixel, no shader (`texelArea`) |

## Melhorias feitas e como foram feitas

- **Controles estilo FPS de PC** (`patches/core/DefaultControls.cs`):
  - WASD anda e o mouse gira;
  - botão direito mira (R1) e botão esquerdo atira;
  - Q/E trocam item;
  - scroll e 1/2 trocam de arma;
  - F1 abre o menu.
- **Widescreen 16:9** (`patches/widescreen/*`): ganchos gerados por `tools/make_widescreen_config.py` para as 10 fases. Só a fase 05 foi verificada.
- **Interpolação a 240 Hz** (`RecompOne.Runtime/Gpu/Interp/ScreenMatcher.cs`, `FlatRefine.cs`):
  - cenário reprojetado em 3D com a câmera interpolada;
  - personagens como peça única;
  - HUD fixo.
- **Mouse e analógicos no estilo PC** (`InputManager.ApplyDigitalLook`, `MouseLook.Digital`): o 007 só lê o direcional digital (testado: analógico forçado não move nada), então o mouse e os analógicos viram toques nas setas, pressionadas numa fração dos quadros do jogo proporcional à velocidade. Mira aberta (botão direito / R1): só o mouse e o analógico esquerdo movem a mira (WASD, setas e analógico direito ficam sem efeito, `MouseLook.AimBlockedButtons`; Q/E continuam inclinando); eixo vertical do mouse no sentido natural. Mira fechada: mouse para os lados e analógicos giram como as setas. Também corrigido: um controle conectado anulava o mouse (os analógicos agora são combinados por eixo). Sensibilidade: `TND_MOUSE_SENS`, `TND_MOUSE_TURN_SENS`; `TND_MOUSE_ANALOG=1` volta ao modo antigo.
- **Mira nativa (fase 05)** (`patches/core/NativeAim.cs`): o mouse escreve direto nos ângulos do Bond/mira, vetor de rotação int16 (4096 por volta) em `0x800EA6C8` (vertical) e `0x800EA6CA` (horizontal), achados comparando cópias da RAM (`RECOMPONE_RAM_DUMP`, F9). Giro e mira contínuos em passos finos, sem as setas. Só com a mira aberta (com ela fechada o jogo recalcula o ângulo pelo corpo; o mouse gira pelas setas). Sensibilidade nas opções de controle ("Sensibilidade da mira" e "do giro", `input.aim_sensitivity`/`input.turn_sensitivity`); base `TND_YAW_SCALE` 0,75 unidade por pixel; limites verticais `TND_PITCH_MIN/MAX` (-700/+400: acima de ~+400 o céu fica com uma faixa preta, porque o jogo só monta o céu para a inclinação que ele permite), `TND_NATIVE_YAW=0` desliga. Outras fases ainda usam as setas (falta achar o endereço em cada uma).
- **Mouse com menos atraso:** sem suavização; pixels crus somados por quadro do jogo e a decisão do direcional vale no instante em que o jogo lê o controle.
- **Q/E trocam o item da aba esquerda num toque:** a macro abre a lista (Triângulo), espera 250 ms (`TND_ITEM_OPEN_MS`), troca para a aba de itens (Esquerda) e sobe/desce um item.
- **Opções de controle:** caixa "Controles originais" (`input.original_controls`: desliga mira/giro pelo mouse e o bloqueio do WASD, jogo como o original) e seletor "Dispositivo / layout de controle" (`input.layout`: Automático (padrão), Teclado e mouse, Xbox, PlayStation — por enquanto só guarda a escolha; ícones e troca automática ficam para a tarefa da aba de controles).
- **Taxa de atualização (Hz) no menu de vídeo** (`display.refresh_rate`, `HostWindow.ApplyRefreshRate`): lista as frequências que o monitor aceita na resolução atual e aplica em tela cheia (`glfwSetWindowMonitor`); 0 = padrão do monitor.
- **FPS do menu valendo no launcher:** o `launch.cfg` não força mais 20 fps (`RECOMPONE_FPS` saiu dele).
- **Filtro de textura nítido** (`display.texture_filter` = 3): o texel fica nítido e só a borda entre texels é suavizada. Fica bonito, segundo o usuário.
- **Estimativa de profundidade** (`GpuRaster.FillMissingW`): polígonos com algum canto 3D ficam sempre com perspectiva.
- **Infraestrutura:**
  - repositório git;
  - `launch.cfg`;
  - `RECOMPONE_FPS`;
  - pasta launcher estável;
  - métricas automáticas no scratchpad (`seams.py` para frestas, `flicker2.py`/`jitter.py` para tremida, `motion.py` para suavidade do giro).

### Controles

| Bug | Causa | Solução |
|---|---|---|
| Mira do designador a laser (X) no esquema antigo do WASD | O laser usa as mesmas variáveis da mira, mas o mouse só valia com o botão direito apertado | Tudo da mira (mouse nativo, W sobe/S desce, WASD bloqueado, A/D nos controles originais) passa a valer com qualquer mira aberta: modo de câmera 7 em `0x800EB690` (`MouseLook.SightActive`) |
| Com W ou S apertado, 1/2 não trocavam de arma | A macro toca Cima/Baixo segurando Triângulo; com o direcional já pressionado o jogo não via o toque | Enquanto uma macro roda ela controla o direcional (W/S/setas ignorados por ~0,5 s) |
| Céu preto ao olhar para trás/para cima com a mira nativa | A mira tem três partes que o jogo move juntas: o estado da mira (`0x80115CB8` giro, `0x80115CC4` inclinação, int32), que o céu usa; o alvo da câmera (`0x800EA658`) e a âncora (`0x800EA6C8`), que a câmera persegue como uma mola (`8005A358`). Mexer só numa delas deixava as outras para trás | A mira nativa soma o mesmo passo nas três; limites verticais iguais aos do jogo (-700/+700) |
| Mouse não girava com a mira fechada após a mira nativa | O jogo recalcula o ângulo pelo corpo a cada quadro | Mira nativa só com a mira aberta |

## Bugs e problemas ainda abertos

1. **Tremida do cenário com a câmera lenta a 240 Hz**, em montanha, chão, céu e árvores.
   - Diagnóstico do usuário: é uma característica do jogo, que também aparece no emulador. A câmera e o mundo do PS1 são inteiros, e os saltos de arredondamento a cada quadro lógico, que a 20 fps passam despercebidos, ficam evidentes a 240 Hz.
   - Caminho: mod nativo da câmera.
     - A câmera do level05 fica em `0x800EB3EC`, gravada por `800A90B0` a partir de `8003CE60` e da view em `0x80115C4C`.
     - Recalcular a câmera com precisão em ponto flutuante, sem mudar a lógica do jogo.
2. **Objetos piscando ao virar a câmera**, na versão de desenvolvimento.
3. **Close do Bond na abertura:** uma peça do rosto ou do cabelo sai do lugar em alguns quadros a 240 Hz.
4. **Cunha escura no canto inferior esquerdo**, rara: chão colado na câmera.
5. **Faixa do céu sem nuvens animadas à direita** em alguns ângulos. Aceito por enquanto.
6. **Rotação da câmera para a interpolação só existe nas fases com projetor de terreno** (01, 05, 10 e 12).

## Tentativas que não funcionaram (não repetir)

- Dar posição de subpixel aos vértices dos quadros da metade de baixo da VRAM no modo estável: o cenário inteiro treme (confirmado pelo usuário). É a pista principal da tremida do 240 Hz.

- Verificar frestas em captura de janela 1280x720: a redução da imagem esconde frestas que aparecem em 1080p. Capturar sempre na resolução cheia (scratchpad urst.py com BURST_BIG=1).

- Votar a "série do cenário" por quadro na busca de vértices 3D: fez tudo tremer.
- Estimar a profundidade de polígonos sem nenhum canto 3D pelos vizinhos: a parede de floresta passou a tremer.
- Escolher a câmera como "o transform com mais triângulos": em closes, o personagem ganha do chão.
- "Engordar" a máscara da íris movendo todos os cantos 1 pixel inteiro: os cantos do círculo invadiam o buraco.
- Texturas sem perspectiva (modo afim): ficam como "asterisco".

## Chaves de ambiente (ou `launch.cfg`)

| Chave | Efeito |
|---|---|
| `RECOMPONE_FPS=n` | Sobrepõe o `display.fps` (0 = nativo) |
| `TND_LEGACY_ANCHORS=1` | Busca de vértices 3D original |
| `TND_OLD_FAN=1` | Regra antiga da íris (3 cantos 3D, só triângulos grandes). Não usar: traz o "V" de volta |
| `TND_NO_DEPTH_ESTIMATE=1` | Sem estimativa de profundidade |
| `RECOMPONE_NO_FLAT_REFINE=1` | Sem reconstrução de vértices de subdivisão |
| `RECOMPONE_SCREEN_NO_WORLD=1` | Sem reprojeção 3D do cenário |
| `RECOMPONE_PART_INTERP=1` | Personagens interpolados por membro, em vez de peça única |
| `TND_INT_SCREEN=1` | Vértices na posição inteira do PS1 |
| `TND_NO_PERSP=1` | Texturas sem perspectiva |
| `RECOMPONE_STICK_TEST=lx,ly,rx,ry` | Força os analógicos (diagnóstico) |
| `TND_CLOCK_PROBE=1` | Contadores no log |
| `TND_WATCH_ADDR=hex` | Mostra quem escreve num endereço da RAM |
| `TND_VIEW_DUMP=1` | Mostra a câmera no log |
| `TND_LOG_REGION=x0,y0,x1,y1` | Polígonos numa região (`TND_REGION_CLUT=hex` filtra pela paleta; `TND_REGION_AFTER=s`) |
| `TND_ONLY_FAN=1` | Desenha só a máscara da íris |
| `RECOMPONE_TRI_DUMP=pasta` | Despeja os triângulos durante o giro |
| `RECOMPONE_WORLD_LOG=1` | Erro de reprojeção no log |
| `RECOMPONE_PACE_LOG=1` | Ritmo dos quadros no log |

| `RECOMPONE_FRAME_DUMP=pasta,inicio_s,qtd` | Grava todos os quadros apresentados (240 Hz) para análise |
| `RECOMPONE_REPROJECT_CLASSVIS=1` | Pinta os vértices pela classe da reprojeção (verde rígido, vermelho objeto, ciano girado com a câmera, azul céu, amarelo preso, magenta plano) |
| `RECOMPONE_REPROJECT_EXACT=1` | Posição sub-pixel exata (experimental, desligado: piorava o giro) |
| `RECOMPONE_REPROJECT_FITCAM=1` | Só a câmera estimada pelos pares |

## 240 Hz por reprojeção — rodada de análise por quadros (2026-11-29)

Ferramentas (scratchpad): `scenario.py` (abertura / parado / giro com dump de todos os quadros), `blobs.py` (frestas e flicker em área), `pshift.py` (deslocamento da imagem por quadro, por faixa).

Achados e correções:
1. **Paisagem sem 3D na reprojeção (causa do "puxa e volta")**: com `TND_LEGACY_ANCHORS=1` (vem do `launch.cfg` estável) o terreno, céu e floresta de fundo não tinham ponto 3D e só giravam com a câmera; a câmera orbita o Bond (gira e desloca), então a cada quadro do jogo a imagem voltava ~13 px. Agora o modo reprojeção ignora as âncoras legadas (`NativeGeometry.Legacy`). O estável 20 fps continua igual.
2. **Céu alternando rígido/objeto a cada quadro**: a cúpula gira em torno do próprio centro (875 acima da câmera), não da câmera; e em quadros alternados não tem pares. Nova classe "girada com a câmera": translação igual nos dois quadros → rotação exata das transformações do jogo (Rp·Rnᵀ) em torno do centro. Personagens (modelos de várias partes) ficam de fora.
3. **Classificação**: "só rotação" e "rígido" contam separados; peça não-cenário que a câmera explica fica rígida (árvores não viram objeto).
4. **Cunha preta no chão na borda inferior / barra no topo ao girar**: o culling do terreno não tinha margem vertical; `CullMargin.Vertical` (1/3 da altura, só com interpolação).
5. Posição sub-pixel exata ficou opcional e desligada (fazia o chão/céu tremer).

Medido (giro): árvores/encosta −6 px por quadro constante, sem recuo (antes −7 ×11 e +6 de volta). Abertura e parado: 0 frestas, 0 flicker.
Pendente: na troca de quadro ainda fica 1/3 de passo mais lento; pontas de árvore contra o céu com flicker pequeno; espinho raro no Bond; triângulo plano no canto superior esquerdo.

### Rodada 2 (espinhos no Bond, giro rápido)
- **Espinhos no Bond/objetos**: (a) o cache de deslocamento por pixel misturava pontos de profundidades diferentes no mesmo pixel → agora a chave é o ponto 3D; (b) cantos com ponto 3D de outra peça (associação errada do GTE pelo pixel) → `FixStrayDepth` devolve o canto ao pixel na profundidade da peça (mediana por peça compacta); (c) cantos planos em triângulos de personagens seguem os cantos 3D do triângulo; no cenário, ganham ponto 3D no próprio pixel; (d) peça de personagem sem pares usa a mediana das peças medidas; pares incoerentes não viram "objeto". Log: `[stretch]` com `RECOMPONE_REPROJECT_LOG=1`.
- **Cunhos na borda ao girar rápido com a mira**: margem de desenho fora da tela 1/2 da largura no modo reprojeção (era 1/3).
- Pendente: inimigo distante cujo canto pega a peça do cenário (estica ~35 px), quadrilátero preto no chão em alguns quadros, neve a 20 Hz, tremida leve no chão da abertura.

### Rodada 3 (árvore na frente da câmera, A/D + giro, "V")
- **"V" na abertura voltou**: a chave `TND_LEGACY_ANCHORS` fazia duas coisas; separada em `NativeGeometry.Legacy` (âncoras: desligada na reprojeção, dá o 3D) e `LegacyRaster` (cantos em pixel inteiro na metade de baixo da VRAM: mantida). E triângulos planos sem dono e sem ponto 3D no mesmo pixel (máscara da íris, 2D) ficam como o jogo desenhou.
- **Árvore entre câmera e Bond partida/sumindo ao andar de lado girando**: a parte próxima do tronco é subdividida pelo jogo e não tem 3D; os cantos dela que caem no pixel de um ponto 3D herdam a profundidade e se movem com a câmera (com paralaxe), então o tronco fica inteiro.
- `RECOMPONE_FRAME_DUMP=pasta,inicio,qtd,largura` (largura 1920 = resolução cheia para frestas de 1 px).
- Pendente: frestas mínimas nos inimigos da abertura e tremida leve do chão (não apareceram nas capturas ainda), neve a 240 Hz.

## Renderização desacoplada (em andamento, 2026-11-29)
Objetivo: lógica a 20 fps intacta; o jogo redesenha cada quadro intermediário (240 Hz) com a câmera interpolada.
Mapa do level05 (perfil `RECOMPONE_FRAME_PROFILE=1`):
- `0x8002ACCC` prepara a fase e chama `0x8002DA2C` (um quadro: lógica → VSync → desenho).
- Lógica: `0x8008C504`…`0x80082F68`; câmera calculada em `0x8007EE28`.
- Desenho inteiro: **`0x8002E5C0`** (uma chamada, ~50 mil escritas, monta a OT).
- Envio: callback do VSync (`0x80025800`, ra `0x80025B74`): PutDrawEnv(`0x801396C0`) → DrawOTag (OT alterna `0x800E619C`/`0x800EA19C`) → PutDispEnv(`0x80139728`).
- Câmera: GsCOORDINATE2 em `0x800EA678` (matriz `coord` em `+4`, translação int32 em `0x800EA690`, `workm` em `0x800EA69C`); guinada em `0x800EA6CA` (4096 = 360°). Vista `0x80115C4C` aponta para ela (super). `TND_CAM_TEST=dx` provou que o desenho lê a câmera.
Plano: no gancho `Dispatcher.Around` do desenho: salvar RAM/scratchpad/CPU/GTE/âncoras → desenho real → para cada intermediário restaurar, escrever câmera interpolada (slerp da matriz, lerp da translação), desenhar, enviar a OT do mesmo buffer num quadro à parte (InterpBackend.BeginSide/EndSide) → restaurar. Na publicação seguinte, os intermediários entram entre os quadros N−1 e N; apresentação mostra o mais recente (sem interpolar).
Feito: perfil, gancho `Dispatcher.Around`, `PSMemory.SaveRam/LoadRam/…Scratchpad`, `CpuContext.CopyFrom`, `RECOMPONE_OT_LOG`, `TND_CAM_LOG`.
Falta: estado do GTE e das âncoras (NativeGeometry Vertices/_anchors), BeginSide/EndSide no backend, modo de apresentação "replay", o RenderReplay completo.

### Renderização desacoplada — rodada 1 (TND_RENDER_REPLAY=1)
Funciona: o jogo redesenha 11 vistas intermediárias por quadro lógico (240 Hz) na espera ociosa do próprio desenho (0x80025DB0, flag [0x800E2158]+0x138); custo ~22 ms dentro dos ~45 ms de folga, lógica continua 20 fps. Estado salvo/restaurado: RAM, scratchpad, CPU, GTE, pontos 3D (NativeGeometry.Save/Load). Vistas gravadas à parte (InterpBackend.BeginSide/EndSide) e mostradas em ordem de tempo; quadros reais ficam escondidos (a última vista = câmera do quadro).
Resultados: GIRO perfeito (árvores −5,7 px por vista, constante, sem salto na troca), abertura/parado sem frestas nem flicker, sem crash.
Falta: TRANSLAÇÃO (andar/strafe) ainda anda a 20 Hz: o mundo é guardado relativo ao jogador (registros 0x8011E9E4… a cada 0xA0 mudam todos juntos) e o terreno usa a matriz 0x800EB3EC com translação fixa (0,500,2220) → achar a origem que acompanha o jogador. Posição do Bond: 0x80117854/5C (+cópia 0x8011798C..9C), já interpolada.
Achados: lista enviada pelo callback = a ÚLTIMA desenhada pelo callback (ele envia a anterior durante a espera do desenho); 0x800EB42C é cópia de checagem (interpolar congela). Interpolação genérica de toda a RAM = ASSERT "mlap ran out of polys" / ponteiro inválido → só por faixa e valores de posição (TND_REPLAY_GENERIC, desligado).
Testes sem foco de janela: RECOMPONE_PAD_SCRIPT (controle roteirizado) + scratchpad dumprun.py (presets intro/still/turn/wturn/wdturn). Diagnósticos: TND_REPLAY_LOG, TND_REPLAY_DIFF, TND_REPLAY_SNAPDUMP, TND_REPLAY_CAM (bits), TND_CAM_LOG=from-to, RECOMPONE_FRAME_PROFILE=hex (com tempo por etapa).

### Redesenho — rodada 2 (jogável a 240 Hz)
- **Andar/strafe a 240 Hz**: a origem do terreno segue o jogador em 0x8001E14C..0x8001E158 (achado cruzando as leituras do desenho do terreno, TND_REPLAY_READS, com o que muda andando); interpolada junto com a posição do jogador (0x80117854..5C + cópia 0x8011798C..9C). W+D girando: passo uniforme, sem salto na troca.
- **Câmera por curva** (Catmull-Rom com o quadro anterior e o seguinte, lido da memória viva durante a espera): sem degrau de velocidade a cada quadro (toquinhos). TND_REPLAY_LINEAR=1 volta à reta.
- Ângulo do jogador 0x800EA658/5A interpolado; céu: estado da mira 0x80115CB8/CC4 + cópia 0x800C5B78.
- Vistas por quadro = taxa × intervalo real (não passa de 240). Sub-pixel em todas as vistas (sem LegacyRaster no redesenho): 81% dos vértices exatos.
- Mostrar FPS (Interface): FPS e Hz no canto superior direito com a barra escondida.
- Tentativas desligadas: nuvens fixas por quadro (0x80080CB8 também monta o chão próximo → chão a 20 Hz no strafe; TND_REPLAY_CLOUDS=1), FlatRefine nas vistas (+9% de tremida), "seguidores" da tabela de objetos (aprendeu coordenadas de textura → listras; TND_REPLAY_FOLLOW=1).
- Pendente: objetos próximos (caixotes, barril) andam em degraus no strafe (tabela relativa ao jogador atualizada a cada 2 quadros); 19% de vértices em pixel inteiro (tremida fina).

### Redesenho — rodada 3 (translação ainda a 20 Hz)
- Objetos e tudo no strafe puro andam em degraus: o giro é liso, mas a TRANSLAÇÃO não é interpolada. Teste direto (TND_REPLAY_POKE=addr:delta, soma nas vistas): mexer 0x8001E154/14C (origem lida pelo terreno) e 0x80117854 (jogador) NÃO muda a imagem → só servem para escolher células. As coordenadas desenhadas são calculadas na lógica, relativas ao jogador (células em 0x801Dxxxx via listas de ponteiros 0x800E23xx; objetos montam a matriz na pilha PushMatrix 0x800CF08C a partir dos seus registros).
- Plano: nas vistas, somar à translação do GTE (registradores TR) o deslocamento do jogador entre o quadro e o instante (R·(p_N − p_t)), exceto no desenho do Bond (achar a rotina do modelo do jogador).
- Fundo panorâmico (montanhas) ainda a 20 Hz: achar a variável do seu deslocamento (TND_REPLAY_READS_FN na rotina do fundo).
- Corrigido: corrupção de texturas/tela preta = regra "seguidores" ligada por engano (Follow); VRAM bloqueada nas vistas (Gpu.VramLocked).

### Redesenho — rodada 4 (tremida rápida parado, 2026-11-30)
- **Tremida rápida em pontos do cenário distante (cerca, caixotes/fogo, pé da encosta), mesmo parado**: gravação real da tela (scratchpad `rt.py`: ffmpeg ddagrab a 240 fps; a gravação interna RECOMPONE_FRAME_DUMP deixa o jogo lento e não mostrava) + `parity.py` mostraram pixels alternando a cada quadro da lógica (período 2 = as duas listas de desenho do jogo). Causa: na lista da metade de baixo da VRAM (área com topo 240) a busca de ponto 3D "240 linhas acima" (AnchorRowShift) achava pontos de OUTRO lugar da tela no mesmo pixel (profundidade errada) → canto em sub-pixel num quadro e pixel inteiro no seguinte. No level05 os pontos já vêm com o 240 somado, então a busca deslocada só dava acertos falsos. Desligada no redesenho (TND_REPLAY_ROWSHIFT=1 volta). Medido: pixels alternando 4157 → 1; íris sem "V"; giro W+D normal.
- Diagnóstico: TND_PARITY_LOG=1 (cantos exatos numa lista e não na outra, com origem A=endereço, W=palavra, S=deslocada), `[halves]` no TND_REPLAY_LOG.
- **Fogo do latão sumia no quarto direito da tela (widescreen, também no estável 20 fps)**: a rotina de partículas de cada fase (level05 0x80065618) descarta o sprite com borda esquerda > 512 por CONSTANTE (não pela largura da tela que o WideSpace alarga); 512 = 3/4 da tela 16:9. Corrigido com cópias da rotina (folha, sem chamadas) com o limite 512+2m, rodando no lugar dela (Dispatcher.Arounds): `patches/widescreen/WideParticles.cs` + `WideParticles.g.cs` gerado por `tools/make_wide_particles.py` (fases 01,02,03,05,07,08,09,10,11,12, USA e PT-BR). TND_NO_WIDE_PARTICLES=1 desliga. Diagnóstico novo: TND_WATCH_CLUT=hex (quem escreve o pacote de uma paleta).
- **Cunha preta pequena no canto inferior direito ao girar (W+A girando para a esquerda reproduz)**: quad do chão colado na câmera descartado pelo teste de caixa do WideTerrain (QuadAfter/CellsAfter) porque um canto estourou a projeção do GTE (coordenada saturada em ±1024: a caixa não diz onde o quad está; o desenho usa os pontos 3D). Agora quad com canto saturado é mantido (TND_TERRAIN_SATURATED_CULL=1 volta). Medido: pior caso 2050 → ~440–1000 px, menos quadros. AINDA SOBRA às vezes (quad com canto atrás da câmera? `TND_NEAR_CULL_LOG=1` registra [nearcull]/[behind]); TND_TERRAIN_ALL=1 também não zera.
- Pendentes relatados pelo usuário: risco preto raro entre polígonos do chão; risco na mochila com a AK-47 em algumas poses (costuras de precisão).
- **Buraco escuro no chão ao nascer (à esquerda do Bond, mostra o fundo)**: causado pela regra "manter quad com canto saturado" (commit 90dba6d) — trazia de volta quads inteiros fora da tela (todos os cantos em x=1023). Regra desligada (TND_TERRAIN_KEEP_SATURATED=1 só para teste); medido: chão normal de novo. A cunha do canto inferior direito (W+A girando à esquerda) volta ao estado anterior — PENDENTE: o teste de caixa está certo para os quads registrados; a cunha deve vir de quad com canto atrás da câmera ou do recorte próximo (TND_NEAR_CULL_LOG=1: [nearcull]/[behind]/[keepsat]).
- **Cunha preta no canto inferior direito (W+A girando à esquerda) — CAUSA ACHADA**: aparecia só em algumas vistas intermediárias (4–7 quadros, menos que um quadro da lógica). O desenho escolhe as células do chão pela câmera 0x800EA220 (matriz) / 0x800EA234 (posição), que não era interpolada: nas vistas de um giro ela ficava no ângulo do quadro da lógica e faltavam as células da borda de trás. Agora interpolada por padrão (TND_REPLAY_CAM=0 desliga). Medido W+A: 9–12 quadros com cunha → 0 (duas rodadas); chão ao nascer normal. Margem maior (TND_OVERSCAN_DIV) não resolvia.
- Testes automáticos: RECOMPONE_MUTE=1 (sem som); scratchpad rt.py abre o jogo no 2º monitor (60 Hz: só 1 de 4 quadros chega a ele; RT_PRIMARY=1 usa o principal de 240 Hz para medir tremida).

### Ferramentas de teste (2026-11-30)
- **Save state** (F5 salva, F8 carrega; level05): ponto seguro = entrada do desenho 0x8002E5C0 (mesma pilha do host; carrega só vindo do mesmo endereço de retorno). Guarda RAM, scratchpad, CPU, GTE e VRAM (cópia da CPU e do backend) em `savestates/level05.sav`. Não guarda SPU/CD (música pode falhar ao carregar). Testado: carregar volta à imagem salva (diferença 1,7 contra 29,9 depois de girar), jogo segue normal.
- **Diagnóstico ao vivo** (`TESTE_240hz_diagnostico.bat`, TND_LIVE=1): arquivo `live.cfg` lido em tempo real — `noviews=1` (só quadros do jogo), `drawall=1`, `keepsat=1`, `log=1` ([nearcull]/[behind]/[keepsat] marcados view/game), `save=1`/`load=1`.
- Cunha no canto inferior direito (ponto do usuário, câmera parada): existe também nos quadros do jogo (não é do 240 Hz) e não muda com drawall/keepsat → suspeita: limite da grade de subdivisão do chão próximo (pensada para 4:3).
- **Cunha no canto inferior direito no ponto do usuário (save `savestates/cunha_usuario.sav`)**: aparece IGUAL no modo estável 20 fps (não é do 240 Hz) — problema de widescreen. Descartado como causa: margem de descarte (overscan 0/2/3), janela de recorte dos polígonos próximos (largura/altura, `clipx/clipy`), profundidade de subdivisão (`clipdiv`), desenhar todo o chão (`drawall`), quads saturados (`keepsat`). Os polígonos do chão no canto são 2D (paleta 78A0, sem ponto 3D), escritos pelo laço de desenho do terreno `func_800765C0` (RA 0x80076750); um deles termina na aresta reta (592,242)-(724,190) que forma a cunha. A grade de subdivisão próxima nesse ponto fica acima da tela (y ≤ 93). Próximo: ver como 0x800765C0 decide/limita os quads perto da câmera (provável limite de 4:3 em outra rotina).
- Ferramentas: scratchpad `loadrun.py` (abre, carrega o save e aplica testes ao vivo, mede o canto); `TND_WATCH_CLUT=hex,minX,afterMs`.
- **Cunha (chão invisível mostrando o fundo) — estado em 30/11, PENDENTE**: reproduzível com `savestates/cunha_usuario.sav` (scratchpad loadrun.py, monitor principal). Descartado também: grade próxima maior (corrompe: pacotes/UV fixos para 8x8; buffer de 9x9 registros em 0x8012B8F8), repetir a grade deslocada (mesmos pacotes duas vezes na OT → laço infinito, tela preta), recortar vértices da grade atrás da câmera (`clipbehind`), recortar quads do terreno com canto atrás da câmera (`quadclip`: 17 mil quads recortados e desenhados, canto inalterado). Achados: grade próxima 8x8 de 2040 unidades, posicionada por octante (tabelas 0x800C6EC0/0x800C6EE0 → 0x800C7134/7138, func_80082070); desenho do chão próximo em func_80075680 (0x80080CB8 gera/projeta, 0x80080FF8 escolhe/desenha); registros do terreno: vértice em +0/+4/+8, SXY +0x10. Próximo teste pendente: `allquads=1` (desenhar todo quad descartado) para saber se o chão que falta é de quads do terreno ou de outra rotina.
- **Cunha — CAUSA ACHADA (01/12), ADIADA a pedido do usuário**: `allquads=1` não muda nada (nenhum quad do canto chega a ser avaliado). A fase é uma trilha de 351 fileiras × 18 colunas e o jogo desenha só uma janela de 20 fileiras (func_8007A034: início 0x8012D1E4 = fileira do jogador − 10, ±6 conforme a direção em 0x8012D160, preso em [0, total−21]). No ponto do usuário o Bond está na fileira 9 olhando para trás → início pedido −7, preso em 0: o canto da tela larga enxerga ANTES da fileira 0, onde a fase não tem chão (em 4:3 nunca aparecia). Só ocorre perto do começo (e talvez do fim) da fase olhando para a borda. Correção possível (trabalhosa): desenhar fileiras "virtuais" antes da 0 repetindo a primeira. Linha de teste `allquads` mantida em WideTerrain.QuadAfter (só com live.cfg).

### Céu/nuvens a 240 Hz (01/12)
- Medição (scratchpad `skytap.py`: deslocamento por quadro de regiões da gravação real, correlação de fase): nos toques de giro a encosta andava liso e o céu em degraus de 1 pixel do console (2, 0, 2, 0…); parado, a deriva das nuvens pulava ~4 px a cada 0,1 s e às vezes ia e voltava num quadro.
- **Causa 1 — cantos do céu sem ponto 3D**: a grade das nuvens (9x9, 0x80080CB8 projeta, 0x80080FF8 desenha) guarda a palavra de tela pela pilha; a busca por palavra falhava em ~13% dos cantos nas vistas e ~80% nos quadros do jogo. Correção `patches/core/CloudLayer.cs`: pega o ponto 3D de cada registro na projeção e entrega aos cantos dos pacotes pelo endereço (TND_SKY_ANCHORS=0 desliga). Tolerância palavra×ponto exato 1 → 1,5 px (`RECOMPONE_ANCHOR_FIT`; o GTE erra um pouco mais de 1 px nas bordas): cantos imprecisos nas vistas 13% → 3%.
- **Causa 2 — deriva em texels inteiros**: u = byte 0x800C7132 sobe 1 quando o contador de vblank [[0x800E2158]+0x34] ≥ 4 (sobe irregular, 1–3 por quadro, pela interrupção). Correção: fase contínua com a velocidade média medida dos passos do jogo; vistas usam a fase entre os dois quadros do jogo; parte inteira vai para u, fração desloca a grade em x (2040/63 unidades por texel). TND_CLOUD_DRIFT=0 desliga, TND_CLOUD_LOG=1 registra.
- Resultado medido (toques RIGHT 0,1 s, monitor principal): quadros com o céu fora do ritmo do cenário 31% → 4%; parado, nenhum salto > 0,6 px (antes ~4 px).
- Diagnóstico novo: TND_EXPLAIN_CLUT=hex (por que os cantos daquela paleta não acham ponto 3D; céu = 7CA0).

### Abertura a 240 Hz (01/12)
- **Transição "rápida demais" entre as cenas**: nos cortes de câmera (posto → close do Bond → jogo) as vistas interpolavam a câmera entre os dois lugares: um voo relâmpago pelo mapa em 1/20 s. Agora corte = salto > 1200 unidades (ou giro > 90°) entre dois quadros do jogo: as vistas mostram a cena nova e a curva não usa quadros do outro lado (RenderReplay.CameraState.IsCut; TND_CUT_DIST). Medido: jogo correndo/girando salta ≤ 475; cortes ~2600.
- **Chão/montanhas tremendo durante a íris**: durante a íris só os quadros do jogo aparecem; o `launch.cfg` estável liga TND_LEGACY_ANCHORS, que cortava a geração "older" onde estão os pontos do chão desses quadros (96% dos cantos em pixel inteiro). Agora a geração older vale nos quadros do jogo com o redesenho (não nas vistas: lá ela causava tremida, medido 4,6 px/quadro parado). Cantos imprecisos nos quadros do jogo 96% → 3%.
- **Chão "dando zoom" quando os inimigos passam (abertura)**: quadrados grandes do chão perto da câmera têm um canto fora da tela que o GTE satura (±1023): vários pontos com a mesma palavra → conflito → canto sem ponto 3D → o quadrado inteiro desenhado de outro jeito, entrando e saindo; e o pé do inimigo sobre um vértice do chão dava a mesma palavra. Agora as palavras ambíguas guardam todos os candidatos e o renderizador escolhe o ponto coerente com os cantos exatos do polígono (mesma transformação do GTE primeiro, menor soma de distâncias, sem rival a 1,25×); tolerância maior fora da tela. NativeGeometry.TryResolve; RECOMPONE_NO_RESOLVE=1 desliga, RECOMPONE_RESOLVE_LOG=1 registra recusas. Medido (TND_SHOW_IMPRECISE=1 pinta polígonos com canto sem ponto): área magenta na cena do posto 1191 → 43 px/quadro, quadros com mancha grande 449 → 0 (de 1000). Sobram cantos atrás da câmera (sem ponto possível) e sprites 2D (bafo dos inimigos).
- Diagnósticos novos: TND_SHOW_IMPRECISE=1, TND_EXPLAIN_BIG=1, TND_ZCHECK=1, TND_EXPLAIN_CLUT=hex,ms.
- **Meio segundo do cenário inicial entre a cena dos inimigos e a do texto (01/12)**: na troca de cena o jogo desenha 4–5 quadros da cena nova sem o Bond (árvores do início), e um quadro ANTES de as variáveis de câmera acompanhadas mudarem. Agora: quadro com corte logo à frente (câmera do quadro seguinte saltou) e o quadro do corte não ganham vistas, por 200 ms (TND_CUT_HOLD_MS) nenhum ganha; e o IdleRedraw não recompõe a tela do console enquanto houve vista nos últimos 500 ms (InterpBackend.HoldsScreen) — a tela segura a última vista da cena anterior e troca direto para o close do Bond. TND_CUT_SHOW=1 volta ao anterior; TND_CUT_TRACE=1 / TND_CUT_DUMP=dir diagnosticam. Jogo normal inalterado (parado 0 px oscilando, vistas 23 ms).
- **Som estourando / tiro da AK-47 em loop infinito (01/12)**: as interrupções (vblank do jogo, timer do driver de som) eram atendidas DENTRO das vistas, na cópia da memória: as escritas no chip de som ficavam, o estado do driver era descartado. Medido (TND_IRQ_LOG=1, 40 quadros atirando): estável 20 fps keyon 2–7; redesenho antigo ~10 com METADE dentro das vistas (sons disparados duas vezes, a partir de estado velho). Agora nenhuma interrupção roda numa vista: timers atendidos entre uma vista e outra no estado real (≤2,5 ms de atraso); vblanks contados e entregues depois das vistas (o callback de vblank dorme até a hora da troca — HoldFlip — e travaria as vistas). Resultado: vblank 80 atendidos/40 fundidos = idêntico ao estável; keyon 3–5, 0 dentro das vistas; parado 0 px oscilando; vistas exibidas 99,5%; quadro 50 ms. TND_REPLAY_IRQ_OLD=1 volta ao anterior. Tentativas descartadas: atender tudo entre vistas (o vblank dormia no meio: vistas atrasadas, ~210 fps); adiar tudo para o fim (2/3 das batidas do timer fundidas).
- **Frestas em animações/chão no modo 20 fps (01/12)**: a resolução de palavras ambíguas (TryResolve) e a tolerância 1,5 px valiam também no 20 fps, onde os cantos ficam em pixel inteiro de propósito: alguns cantos ganhavam sub-pixel, os vizinhos não → frestas. Agora as duas valem só com TND_RENDER_REPLAY=1 (onde foram medidas). Aguardando confirmação do usuário nos dois modos.
- **Controle de videogame — FEITO no dev (01/12), aguardando teste do usuário**: analógicos estilo FPS (MouseLook.FpsSticks; TND_PAD_CLASSIC=1 volta ao antigo): esquerdo anda (Cima/Baixo segurados) e faz strafe (L2/R2 segurados), direito gira; mirando, o direito move a mira (nativo, TND_PAD_AIM_SPEED). Botões (patches/core/PadLayout.cs, padrão de controle novo PortSettings.PrimaryAnalog): RT atira, LT mira, A olhar/abrir/falar, X usar item, B agachar, Y triângulo, Start/Back. LB = itens (toque: próximo item; segurando: lista aberta + direcional cima/baixo), RB = armas (toque: próxima arma; segurando: lista + direcional). Camada do jogo via InputManager.GamepadLayer/PadDown. settings.json do dev atualizado (cópia do anterior no scratchpad).
- **Controle de videogame — pedido original do usuário (01/12)**:
  - Analógico esquerdo gira o personagem em vez de andar para os lados (strafe): deve mover (frente/trás/lados) e o direito girar/mirar.
  - Layout como FPS atuais ("o meu Black" ou similar — confirmar com o usuário qual jogo/perfil de referência): mirar (gatilho esquerdo), atirar (gatilho direito), agachar, etc.
  - Itens: LB; armas: RB. Mantendo o botão pressionado, cima/baixo do direcional troca o item/arma.
- Ainda a 20 Hz (levantamento): animação do Bond, inimigos (posição e animação), partículas (fogo, neve, bafo), e os ~3 s da íris (só quadros do jogo). O redesenho interpola só a câmera (e a deriva das nuvens).

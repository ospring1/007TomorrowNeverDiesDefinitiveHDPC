# 007 Tomorrow Never Dies PC — estado e próximos passos

Atualizado em 28/11/2026.

## Feito e confirmado
- Jogo roda (USA). Velocidade correta: lógica das missões a 20 fps (3 vblanks; F7 alterna 2/3/4/5).
- Controles estilo FPS de PC (`patches/core/DefaultControls.cs`):
  - WASD só anda;
  - mouse gira;
  - botão direito mira (R1), botão esquerdo atira;
  - Q/E trocam item e inclinam enquanto mira;
  - scroll e 1/2 trocam de arma;
  - Enter = Start.
- Menu da UI em tela cheia: abre e fecha só com F1, o cursor fica escondido e os cliques não passam para o jogo.
- Widescreen 16:9 completo na fase 05: jogabilidade, HUD nas bordas, apresentação, faixa do objetivo, loading e transições.
  - Bugs corrigidos:
    - piscada colorida no fim do loading;
    - "V" na abertura em círculo;
    - objetos próximos cortados na borda 4:3;
    - buraco do céu à direita.
  - Detalhes técnicos: veja a memória do projeto e os comentários em `patches/widescreen/*.cs`.
- Limitação aceita: uma faixa estreita do céu à direita fica sem as nuvens animadas em alguns ângulos (fases 01/05). A grade de nuvens do jogo tem tamanho fixo para o 4:3. Opções para o futuro: esticar o passo da grade ou deslocá-la conforme o ângulo da câmera.

## A testar
- [ ] **Versão PT-BR (dublada):** testar o jogo inteiro. Ela tem código MIPS próprio, recompilado como variante `_ptbr`. Corrigir o que falhar.
- [ ] **Widescreen nas outras fases** (01, 02, 03, 07, 08, 09, 10, 11, 12): os ganchos foram gerados para todas, mas só a 05 foi verificada.
- [ ] **Weapon tab:** confirmar se a aba de armas piscando com a macro Q/E é comportamento normal do jogo; comparar com o emulador.

## Próximos objetivos
1. **240 Hz de verdade.**
   - Hoje o contador mostra 240, mas visualmente parece 60 fps ou menos.
   - Só parte dos triângulos interpola (gargalo: `badPose`, a identidade do transform entre quadros).
   - Precisa de um patch de identidade estável por objeto, como o InterpGroupPatch do MediEvil. Diagnóstico: `jogar_debug.bat` / `TND_CLOCK_PROBE=1`.
2. **Mirar com o mouse.**
   - Com o botão direito pressionado (modo mira), o movimento do mouse deve mover a mira.
   - Hoje é preciso usar WASD, porque no jogo a mira usa o mesmo direcional do movimento.
   - Caminhos possíveis:
     - mapear o delta do mouse para o direcional só durante a mira;
     - escrever direto nas variáveis da mira no jogo;
     - suavizar e acelerar o movimento.
3. **Aba de controles no launcher**, como no Syphon Filter e no Black:
   - escolha de layout e ícones de botões: Teclado e Mouse (padrão), Xbox e PlayStation;
   - modo de detecção automática: ao conectar ou mexer no controle, troca sozinho para o layout dele;
   - remapeamento sem teclas duplicadas.
4. **Qualidade de vida do MediEvil, do Syphon Filter e do Black**, na medida do possível:
   - filtro anisotrópico;
   - anti-aliasing;
   - FOV ajustável;
   - distância de renderização de inimigos e itens;
   - correção de cores;
   - cheats (DuckStation chtdb, GameFAQs);
   - launcher em inglês e português, selecionável nas configurações.
5. **Texturas HD próprias.** Não existe pacote pronto, então vamos criar. Elas vão na pasta `replacements`. Ferramentas de dump/replace de texturas do RecompOne.
6. **Empacotamento:**
   - pasta `game` ao lado do exe;
   - `mods` e `replacements`;
   - README e publicação.

## Diagnósticos úteis (variáveis de ambiente)
- `TND_CLOCK_PROBE=1`: lógica/s, interpolação, âncoras e contadores de widescreen.
- `TND_LOG_DISP=1`: qual área da VRAM é exibida, por quadro.
- `TND_LOG_REGION=x0,y0,x1,y1` + `TND_REGION_AFTER=s`: polígonos numa região, com vértices nativos.
- `TND_WATCH_2D=y0,y1,minW,s[,b|t|r|rb]`: quem escreve o pacote de um prim 2D.
- `TND_CULL_LOG=1`: objetos escondidos pelo culling e o motivo.
- `TND_LOG_DRAWENV=1`: PutDrawEnv e fills.
- `TND_NO_NATIVE`, `TND_NO_ANCHORS`, `TND_ONLY_FAN`, `TND_WIDE_NOCLIPX`, `TND_NO_PICCHECK`: testes de isolamento.

# YARG LAN: mudanças feitas

Fork do YARG (branch `lan-multiplayer`) para jogar em rede local entre um PC Linux e um PC Windows.

## 1. Multiplayer LAN

### Encontrar e entrar numa sala
- **Descoberta automática:** o host anuncia a sala na rede (UDP, porta 7777, uma vez por segundo). O menu LAN lista as salas encontradas com "Join {nome}'s room (IP)".
- **Nickname:** é pedido antes de entrar na primeira vez. Fica salvo (`PlayerPrefs` "LanNickname") e pode ser editado pelo menu LAN.
- "Join by IP..." continua disponível como alternativa.

### Escolha das músicas e setlist
- Ao entrar no lobby, o jogador vai direto para a escolha de músicas.
- **Só aparecem as músicas que todos os jogadores têm.** Se um jogador não tiver a música, ela some para todos.
- **Setlist compartilhada**, que todos podem editar em tempo real:
  - lixeira ao lado de cada música para remover;
  - "Start playlist" (verde, à esquerda) e "Add more songs" (azul, à direita), lado a lado.
- O modal da setlist abre só para quem adicionou a música. Os outros recebem uma notificação: "fulano added Música - Artista".
- As músicas tocam em sequência. Depois de cada uma, todos voltam para a seleção de dificuldade, que mostra qual é a próxima.
- Em LAN, a velocidade da música fica sempre em 1.0.

### Menu principal dentro de um lobby
- **Quickplay** vira "Return to Lobby", com um ícone de pessoa e o número de jogadores na escolha de músicas.
- **LAN** vira "Exit Online", que sai da sala.

### Robustez
- Se alguém sai durante a escolha da música ou o carregamento, ninguém mais fica preso em "loading" ou "waiting". Todos voltam e a playlist para.
- Quando o host sai, o lobby fecha para todos, a setlist é apagada e todos voltam ao menu principal.

## 2. Banda 3D no fundo

A banda toca num palco à noite, no pátio do castelo do Mario 64 (escala 15x), e é renderizada em tempo real.

| Personagem | Função | Animação |
|---|---|---|
| Homer Simpson | Bateria | Sentado, baquetas alternando, cabeça no ritmo |
| Tung Tung Sahur | Vocal | Braço no microfone, corpo se distorcendo (de propósito), taco balançando |
| Mordecai | Guitarra (o rastelo) | Balanço do corpo inteiro |
| CJ | Baixo | Balanço e pulinhos com o baixo |

- **Câmera:** corta a cada 2,5 a 4,5 segundos entre closes dos personagens e planos abertos da banda. Ela só se move no semicírculo da frente (no máximo 180°) e nunca olha para trás. A pista não se move.
- **Luz:** luar azulado e 4 refletores coloridos.
- **Quando aparece:** a banda substitui o cenário padrão ou global. Se a música tiver vídeo ou cenário próprio, o jogo usa o da música.
- **Sem plateia,** por escolha do usuário.

### Arquivos
- **Cena no Blender:** `~/Área de trabalho/YARC-banda/palco.blend`.
- **Modelo exportado:** `Assets/LanStage/Resources/LanStage.fbx` e `Textures/`. Está no `.gitignore` porque os modelos têm direitos autorais e o repositório é público.
- **Código:**
  - `Assets/Script/Gameplay/LanStage.cs` carrega o palco, a câmera e as luzes.
  - `Assets/Script/Gameplay/BackgroundManager.cs` usa o palco no lugar do cenário padrão.
  - `Assets/Editor/LanStagePostprocessor.cs` importa o modelo com animação legacy em loop, sem luzes nem câmeras do Blender.

## 3. Builds

| Plataforma | Arquivo |
|---|---|
| Windows | `Build/YARG-LAN.zip` |
| Linux | `Build/YARG-LAN-Linux.tar.gz` (pasta `Build/YARG-LAN-Linux/`) |

- **Atalho na área de trabalho:** "YARG LAN (bateria)" roda `yarg-lan-bateria.sh`, que abre o jogo Linux e o bridge da bateria do Xbox 360.
- **Teste local com duas instâncias:** uma nativa no Linux e outra no Proton 11.

## 4. Observações

- **Atraso entre as instâncias:** testando as duas no mesmo PC, há um leve atraso, que vem do início da música e da camada de áudio do Proton. Cada jogo julga as notas do outro pelo tempo da música, então a pontuação não é afetada. Entre dois PCs isso não deve ser perceptível.
- **Commits:** nada foi commitado ainda.

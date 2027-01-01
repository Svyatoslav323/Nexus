# Discord Rich Presence у NEXUS

## Реєстрація (один раз, робить власник NEXUS)
1. Відкрийте https://discord.com/developers/applications → **New Application**.
2. Назва: **NEXUS** (саме її Discord показує у профілі).
3. **General Information**: скопіюйте **Application ID**. За бажанням додайте іконку та опис.
4. **Rich Presence → Art Assets**: завантажте всі файли з `Assets/Discord`. Імена ключів мають точно збігатися з іменами файлів:
   `nexus_logo`, `activity_edit`, `activity_git`, `activity_run`, `activity_view`.
   Нові зображення можуть з'явитися не одразу.
5. Вставте ID у `BuiltInApplicationId` у `Services/DiscordPresence.cs` і зберіть NEXUS.
   Для перевірки без перезбирання: змінна середовища `NEXUS_DISCORD_APP_ID`.

Client Secret, токен бота та OAuth **не потрібні**. Не додавайте їх у проєкт.

## Технологія
Локальний Discord RPC через IPC (канал `discord-ipc-0…9`), команда `SET_ACTIVITY`.
Документація: https://docs.discord.com/developers/topics/rpc
Для ігор Discord радить Social SDK; NEXUS потрібен лише статус, тому нативна бібліотека не додається.

## Приватність
- За замовчуванням функція вимкнена; після ввімкнення репозиторій і гілка приховані.
- Ніколи не передаються шляхи, назви файлів, тексти комітів, акаунти, remote URL.
- Ці чотири налаштування не входять в експорт та імпорт даних.

## Collaboration
Спільних сесій у NEXUS ще немає. Коли з'являться, достатньо задавати
`MainWindow.CollaborationParticipants` (кількість або `null`).

## Ручна перевірка на Windows
- [ ] Без запущеного Discord NEXUS відкривається і працює як завжди.
- [ ] Запустити Discord: за пів хвилини з'являється статус.
- [ ] Перемикати вкладки, відкрити файл, запустити команду: статус змінюється.
- [ ] Перезапустити Discord: статус повертається.
- [ ] Вимкнути показ, потім увімкнути; приховати репозиторій і гілку.
- [ ] Вийти з NEXUS: статус зникає.

Якщо статусу не видно, перевірте в Discord: Settings → Activity Privacy → показ активності ввімкнено.

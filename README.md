# kouki-module-obsidian

Модуль Obsidian v2 для Kouki: источник правды по содержимому заметок и истории правок.
Файлы vault пишет только расширение Obsidian; модуль хранит экземпляр заметки и историю
изменений обратимыми диффами в своей БД `obsidian.sqlite`.

Спецификация: `../notes-updated/Спецификации/Спецификация — T140 (модуль Obsidian v2: источник правды и канал синхронизации).md`.

## Сборка и тесты

```bash
dotnet build kouki-module-obsidian.slnx --artifacts-path ../_scratch/artifacts-t140 -m:1 -nodeReuse:false
dotnet test tests/Kouki.Module.Obsidian.Tests/Kouki.Module.Obsidian.Tests.csproj --artifacts-path ../_scratch/artifacts-t140 -m:1 -nodeReuse:false
```

Модуль ссылается на проекты ядра `../../Kouki/Kouki.Shimi`, `../../Kouki/Kouki.Mugura`,
`../../Kouki/Kouki.Kagedama.Contracts` и не меняет `Kouki.slnx`/`Kouki.Tests`.

## module.json

`module.json` лежит в корне и копируется в артефакт сборки.
Поля: `id`, `version` (0.1.0), `apiVersion` (1), `entryAssembly`.

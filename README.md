# QOL Mods

Quality of life for [LocalExile](https://github.com/LocalExile/LocalExile), set up on one web page. One mod, one page:
each update adds a feature.

## Use it

1. Install **QOL Mods** from Waypoint's Browse panel.
2. In game, type `/qolmod`: the QOL page opens in your browser (`http://127.0.0.1:6136/`).
3. On the menu, turn on the mods you want, then click one to set it up. Every mod is off until you turn it on.

The page only opens on the computer that runs the server.

## QOL button

The **QOL Mods** button sits at the lower left of the HUD. Click it to open the same page as `/qolmod`.

To hide the button, turn off **Show the in-game button** (`showHudButton`) in the mod's settings. The `/qolmod` command keeps working.

## See an item's score

**Ctrl + left click an item**: its score appears in the chat, for example `Ruby Ring: 187`. The higher, the better.

- It works on your inventory, your worn gear and your stash. The click keeps its normal effect.
- Want another shortcut? On the QOL Filter page, click the shortcut box and press yours: one key, or Ctrl, Shift or Alt
  with a key or a mouse button.
- Good drops write their score in the chat by themselves.
- It needs the LocalExile Client Extender (LECE): in Waypoint, *Settings > LECE*, then restart the game. Without it, pick up the
  item and type `/score`.
- Scores follow the stats you set on the QOL Filter page. Both messages can be turned off there.

## QOL Filter

The concept is simple: if an item on the ground is identified, it means that, overall, it is superior to the piece you have equipped.

By default, every stat carries the same weight. You can adjust the value of each one to suit your build.

1. Turn QOL Filter on, open its page and choose the loot filter you use in game. QOL adds a few rules at the top of it.
2. In game, reload the filter: *Options > Game > Item Filter*, the button next to its name. Do it after each change on the
   page.
3. Every stat is worth the same at first. Pick an item type on the page and set how much each stat matters to you. *Try 500 rares* shows what you would get.

Good to know:

- An item is compared with the one of the same type you wear (two rings: the weaker one). With nothing to compare to, or
  with a unique, a fixed score per item type is used; you can change it on the page.
- Items that are not good enough are shown in small grey text. You can hide them instead, or leave them as they are.
- Turn off other mods that identify drops, such as *autoidentify*.

- The official game reads the same loot filter files. Turn QOL Filter off to take its rules out of yours; do it before you
  uninstall the mod too.

## QOL Flask

Automatically drinks your life and mana flasks, and your utility flasks in combat or on the move. They keep their normal
charges and effects.

- Life and mana flasks: when your life or mana falls under the percentage you choose.
- Utility flasks: when an enemy is close. Quicksilver: while you move.
- **0 means never**, for each percentage and for the distance.
- Use only one mod that drinks flasks at a time.

## QOL Campaign

All paths are open without doing the quests, and so is the Labyrinth. Act 5
gets a portal straight to Kitava, and the portal to the last boss of act 9 is open when you arrive. The bosses are still
there to fight.

Turn on the other parts you want:

- **Passive quest points**: killing the last boss of an act gives the passive points of the quests you skipped in that act.
- **Bonus points** (off at first): extra passive points for each act you finish, 1 per act by default.
- **Experience**: a monster above your level gives **more** experience (+5% per level, up to +100%) instead of the usual
  penalty.

Good to know:

- Change area after you turn the mod on, to open the paths.
- Each character gets its points only once per act. They stay if you turn the mod off, and the skipped quests won't give
  their points again.
- A character that already finished acts gets their points as soon as you turn the option on.
- The settings are for everyone who plays on your server.

Your settings are in `data/mods/qolhub/` and are kept when the mod is updated.

Works with LocalExile 0.9.1-beta. The shortcut is a small client mod for LECE; everything else runs
on the server.

## Contributing

Fixes, ideas and translations are welcome: open an issue, or fork this repository and send a pull request.

- The code is in `Server/`: `Qol.cs` is the page and the menu, and each QOL mod has its own file (`QolFilter.cs`, `AutoFlask.cs`,
  `QolCampaign.cs`).
- `Client/` is the shortcut in game (`qolhub.Client.dll`); `ScoreKey.cs` sends it the player's choice, through
  `ServerBridgeLite.cs` (a file of LECE, do not edit it).
- `qol.html` is the page, and `defaults.json` holds the default stats and scores of QOL Filter.
- To try a change, copy `mod.json`, `settings.json`, `defaults.json`, `qol.html` and the files of `Server/` into
  `Mods/Binaries/qolhub/` of your LocalExile. The server loads them by itself.
- Say in the pull request what you changed and how you tried it in game.

## License

Do whatever you want with it: see [LICENSE](LICENSE) (the Unlicense).

One file is not mine: `Server/ServerBridgeLite.cs` comes from
[LECE](https://github.com/LocalExile/LocalExile-ClientExtender) and keeps its license, GPL-2.0
([LICENSE-LECE.txt](LICENSE-LECE.txt)).

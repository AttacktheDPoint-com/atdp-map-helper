# ATDP map helper

A small Windows program that tells [Attack The D Point](https://attackthedpoint.com/map/) which War Thunder map you are on.
Run it on the PC that runs the game and leave it open. ATDP finds it by itself.

**Get it:** download the zip from [Releases](https://github.com/AttacktheDPoint-com/atdp-map-helper/releases/latest), unzip it
anywhere and run `AtdpMapHelper.exe`.

ATDP recognises many maps without it. A web page is not allowed to read the game's map picture, but this program can, so it
also covers matches the page cannot recognise.

**What it does:** asks the game's own local page (`localhost:8111`) for the map picture, compares it with the list in
`maps.txt`, and answers ATDP on `localhost:8113`.

**What it does not do:** it never touches the game process or its files, sends nothing to the internet, and only answers this
PC and the ATDP page.

If a map is new, the program says so and saves the picture in `unknown-maps`. Open an issue here with that picture and we can add the map.

**Build it yourself:** double-click `build.cmd`. It uses the compiler that comes with Windows. Keep `maps.txt` beside the exe.
Windows may warn the first time because the program is not signed.

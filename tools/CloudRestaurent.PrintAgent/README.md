# CloudRestaurent print agent

A small program for the till's PC. The POS runs in a browser, and a browser cannot choose
which printer a slip goes to. This agent can: the POS hands it a kitchen slip and the name
of a printer, and it prints there straight away, with no print dialog.

Without the agent the POS still works: kitchen slips open in the browser's print window
and go to the PC's default printer.

## Install on a till

1. Build the program once (on any PC with the .NET SDK):

   ```powershell
   dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
   ```

   Copy the `out` folder to the till, e.g. `C:\CloudRestaurent\PrintAgent`.

2. Open `appsettings.json` next to the exe and put the address the POS is opened at in
   `AllowedOrigins` — exactly as it appears in the browser, without a trailing slash:

   ```json
   "AllowedOrigins": [ "https://pos.example.com" ]
   ```

   Only pages from these addresses may print.

3. Make it start with Windows: press `Win+R`, type `shell:startup`, and put a shortcut to
   `CloudRestaurent.PrintAgent.exe` in the folder that opens. Then run it once now.
   It must run as the person signed in to Windows, because it uses that person's printers.

4. In the POS go to **Settings → Printers**. It should say the agent is running. Then open
   **Restaurant → Kitchen Stations**, edit each station, pick its printer, press **Test**
   and save. Which dishes go to which station is set on each category
   (**Catalog → Categories**).

The first time, Chrome may ask whether the site may connect to devices on this computer /
local network. Choose **Allow**.

## Which printers work

- Any printer installed in Windows on the till's PC, by its Windows name — USB, or a
  network printer added in Windows.
- A network printer that is not installed in Windows: use `tcp://192.168.1.50:9100`.

The agent sends ESC/POS commands, which thermal receipt printers understand. An ordinary
office printer will not print these slips. Slips print in Latin characters only; other
scripts (Urdu, Arabic) come out as `?`.

## Checking it

Open `http://127.0.0.1:17777/status` in the till's browser: it lists the printers found.

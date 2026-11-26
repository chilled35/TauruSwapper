# Build TauruSwapper yourself (step by step)

You don't have to trust the ready-made DLL files. This guide shows you how to download the
source code from GitHub and build TauruSwapper on your own PC. The DLL you end up with is built
from code you can read yourself.

**You need:** a Windows 10 or 11 PC, an internet connection and about 15 minutes.
**You don't need:** any programming knowledge, Visual Studio, Git or admin rights (except possibly
for step 1, see the note there).

Every command below goes into **PowerShell**. To open it:

1. Press the **Windows key**.
2. Type `powershell`.
3. Click **Windows PowerShell**. A window with a blue or black background opens. This is where you
   paste commands.

> **To paste a command:** copy it from this page (the copy button on the right of each grey box
> does this), click inside the PowerShell window, then **right-click** (or press **Ctrl+V**).
> Press **Enter** to run it. Paste one grey box at a time and wait for each one to finish.
> It has finished when you see a new line starting with `PS C:\...>`.

---

## Step 1: Install the .NET 10 SDK (the tool that builds the code)

The **SDK** builds programs. It also contains the **Runtime**, which TauruSwapper needs to run,
so after this step you have both.

### Option A: one command (easiest)

Paste this into PowerShell and press Enter:

```powershell
winget install --id Microsoft.DotNet.SDK.10 --exact
```

- If it asks `Do you agree to all the source agreements terms?`, type `Y` and press Enter.
- If a Windows box asks **"Do you want to allow this app to make changes?"**, click **Yes**.
- Wait for `Successfully installed`.

If you see `winget is not recognized`, or it fails, use Option B.

### Option B: download it from Microsoft's website

1. Go to **https://dotnet.microsoft.com/download/dotnet/10.0**
2. Under **SDK** (left-hand column, *not* "Runtime"), find the **Windows** row and click
   **x64**. (Pick **Arm64** instead only if your PC has an ARM processor, e.g. a Surface Pro with
   Snapdragon. If you're not sure, it's x64.)
3. Run the file you downloaded and click **Install**. Click **Close** when it's done.

> **Work laptop?** If the install asks for an administrator password you don't have, ask your IT
> department to install the **.NET 10 SDK** for you.

### Check that it worked

**Close PowerShell and open it again** (it only picks up newly installed programs when it starts).
Then paste:

```powershell
dotnet --list-sdks
```

You should see at least one line starting with **`10.`**, for example
`10.0.100 [C:\Program Files\dotnet\sdk]`.

- **Nothing starts with 10?** Step 1 didn't work. Do Option B.
- **`dotnet is not recognized`?** Close PowerShell, open it again and try once more. If it still
  fails, restart your PC.

---

## Step 2: Download the source code from GitHub

Go to the TauruSwapper page on GitHub. (Whoever gave you TauruSwapper will have sent you the link.
It looks like `https://github.com/<someone>/<name>`.)

### Option A: download a ZIP (easiest, nothing else to install)

1. On the GitHub page, click the green **`<> Code`** button near the top right.
2. Click **Download ZIP** at the bottom of the menu that opens.
3. Open your **Downloads** folder. Right-click the ZIP file → **Extract All…**
4. In the box that appears, replace the folder path with exactly:

   ```
   C:\TauruSwapper-src
   ```

   and click **Extract**.
5. Open `C:\TauruSwapper-src` in File Explorer. You will see **one** folder inside it, with a name
   like `TauruSwapper-main`. Open that folder. You should now see `README.md`, `LICENSE`,
   this file (`BUILDING.md`), `TauruSwapper.csproj` and the `.cs` source files.
6. Click the **address bar** at the top of File Explorer. The full path of the folder appears,
   for example `C:\TauruSwapper-src\TauruSwapper-main`. Copy it (**Ctrl+C**). You'll need it in
   step 3.

### Option B: use Git (if you already have Git installed)

```powershell
git clone https://github.com/<someone>/<name>.git C:\TauruSwapper-src
```

(Swap in the real link.) Your folder for step 3 is then simply `C:\TauruSwapper-src`.

---

## Step 3: Build it

1. In PowerShell, type `cd ` (the letters c, d and a **space**), then paste the folder path you
   copied in step 2, **inside double quotes**, and press Enter. For example:

   ```powershell
   cd "C:\TauruSwapper-src\TauruSwapper-main"
   ```

2. Check you're in the right place:

   ```powershell
   Test-Path .\TauruSwapper.csproj
   ```

   It must say **`True`**. If it says `False`, you're in the wrong folder. Go back to step 2,
   item 5, and copy the path of the folder that has `README.md` and `TauruSwapper.csproj` in it.

3. Build it. This puts the finished app in **`C:\TauruSwapper`**:

   ```powershell
   dotnet publish .\TauruSwapper.csproj -c Release -o C:\TauruSwapper
   ```

   It takes from a few seconds to a couple of minutes. **It worked if the last line says**
   `TauruSwapper -> C:\TauruSwapper\` and you see no **red** text containing `error`.
   Yellow *warnings* are fine.

4. Check the result:

   ```powershell
   Test-Path C:\TauruSwapper\TauruSwapper.dll
   ```

   It must say **`True`**. 🎉 You've built TauruSwapper.

---

## Step 4: Start TauruSwapper

> **Already running a ready-made copy of TauruSwapper?** Quit it first: right-click its number in
> the system tray (bottom right of the screen, near the clock; click the **^** arrow if you can't
> see it) and choose **Exit**, or press **Ctrl+Alt+Shift+Q**. Only one copy can run at a time.

Paste:

```powershell
Start-Process dotnet -ArgumentList '"C:\TauruSwapper\TauruSwapper.dll"' -WindowStyle Hidden
```

A green number like **`1/1`** appears in the system tray (one number per monitor). The first
time, TauruSwapper asks whether to change Windows' own four-finger swipes. Answer **Yes** so
Windows and TauruSwapper don't both react to the same swipe.

There is **no `TauruSwapper.exe`**. This is on purpose: TauruSwapper always runs through `dotnet`.
Don't go looking for an .exe to double-click.

### Make it start automatically when you log in (optional)

1. Press **Windows key + R**, type `shell:startup` and press Enter. A folder opens.
2. Right-click an empty space in that folder → **New** → **Shortcut**.
3. In **"Type the location of the item"**, paste exactly:

   ```
   "C:\Program Files\dotnet\dotnet.exe" "C:\TauruSwapper\TauruSwapper.dll"
   ```

4. Click **Next**, type the name `TauruSwapper`, and click **Finish**.

When it starts, a black window may flash up for a moment and close itself. That's normal.

See [README.md](README.md) for the keyboard shortcuts and what the swipes do.

---

## Updating to a newer version later

1. Quit TauruSwapper (tray icon → **Exit**, or **Ctrl+Alt+Shift+Q**). Your windows all come back.
2. Download the source again (step 2). With the ZIP method, delete the old `C:\TauruSwapper-src`
   folder first. With Git, just run `git -C C:\TauruSwapper-src pull` instead.
3. Do step 3 again. It overwrites the app in `C:\TauruSwapper`. Your settings
   (`tauruswapper.cfg`) are kept.
4. Start it again (step 4).

## Removing it

1. If you want Windows' own four-finger swipes back, right-click the tray icon →
   **Windows touchpad gestures** → **Restore my original Windows swipes**. Then quit TauruSwapper
   (tray icon → **Exit**).
2. Delete the folders `C:\TauruSwapper` and `C:\TauruSwapper-src`, and the shortcut in
   `shell:startup` if you made one.

---

## If something goes wrong

| What you see | What to do |
|---|---|
| `dotnet is not recognized…` | Close PowerShell and open it again. Still failing? Restart the PC. Still failing? Do step 1 again. |
| `The current .NET SDK does not support targeting .NET 10.0` or `NETSDK1045` | You have an older SDK. Do step 1 (it installs side by side with the old one), then close and reopen PowerShell. |
| `MSB1009: Project file does not exist` or `Test-Path` says `False` | You're in the wrong folder. See step 3, item 2. |
| `Cannot find path…` after `cd` | The path is wrong or missing its quotes. Copy it again from File Explorer's address bar and put it inside `"` `"`. |
| `The process cannot access the file … because it is being used by another process` | TauruSwapper is running. Quit it (**Ctrl+Alt+Shift+Q**), then run the build command again. |
| **"TauruSwapper is already running"** message | It's already running. Look for the green number in the system tray. |
| Swipes switch *all* monitors, or do two things at once | Windows' own four-finger swipes are still on. Right-click the tray icon → **Windows touchpad gestures** → **Set Windows' four-finger swipes to work with TauruSwapper**. |
| Windows went missing | Quit TauruSwapper (**Ctrl+Alt+Shift+Q**). It brings every window back. If it crashed, just start it again: it puts hidden windows back on start-up. |
| Anything else | `C:\TauruSwapper\tauruswapper.log` records what TauruSwapper did. Send it to whoever gave you TauruSwapper. |

## Want to check what you're running?

All the source code is in the main folder (the one with `README.md`) as plain `.cs` text files, which you can open
in Notepad. The build uses only Microsoft's own .NET libraries. It downloads no other packages.

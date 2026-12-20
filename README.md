<h1><p align="center">
  <img src="https://lh3.googleusercontent.com/d/1Vb9Olw6jB6T1j4xrpBqmIs9o8VxFz4FI" alt="appicon" width="20%"/>
</p></h1>

<h1>
  <p align="center">Discord RPC for GTA:LCS and GTA:VCS on PPSSPP.</p>
  <p align="center">Supported versions: GTA:LCS - 1.05 and GTA:VCS - 1.03</p>
</h1>

## 
> [!TIP]
> 1. To check your game version first mount your ISO.
> ![Mount ISO](docs/MountISO.PNG)
> 2. Go to `PSP-GAME` folder and open PARAM.SFO in any text editor (notepad and such ;/)
> 3. Check for the game version (usually the first number of the two numbers) to match either 1.05 (for LCS) or 1.03 (for VCS)
> ![PARAMSFO](docs/PARAMSFO.PNG)
>
> **If you have the correct version just run the `GtaRpc.exe` file directly and it will work as intended**

##
> [!WARNING]
> This is what happens when GTA:LCS 3.00 version is loaded and used with the RPC
> ![Buggy3.0](docs/Buggy3.0.PNG)
>
> **The tool just pushes garbage data which leads to the RPC not working as intended**

##
> [!IMPORTANT]
> **Build prerequisites:** Windows 10/11 (64-bit), .NET SDK 10, internet access on first build (NuGet runtime packs)
> 
> 1. Clone the repo: `git clone https://github.com/ricecen0/gtarpc.git`
> 2. `cd gtarpc`
> 3. `dotnet publish GtaRpc\GtaRpc.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -o dist`
> 4. Output in `dist\`: `GtaRpc.exe`, `appsettings.json`, `app_icon.png`
>    
>  **While building you get the three files with each set of uses:**
> 
> `appsettings.json` - Modifying values such as title buffers for mission names and location names (you can modify this easily by using the commands --find-vcs-title and --find-lcs-title
> 
> `app_icon.png` - The app icon ;/
>
> `GtaRpc.exe` - the main executable

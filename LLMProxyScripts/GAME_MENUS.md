# TradeWars 2002 menus (Game X, TWGS v2, TW2002 v3)

Core reference for the agents' game dialogs (user, 2026-12-02: "A full menu scan really should be part of your core
knowledge"). Captured read-only from the game on 2026-12-02 by the CEO's menu survey (`ReadMenuHelpAsync`,
`ReadGameInstructionsAsync`). Keys are sent without Enter unless noted. Check here before guessing a key sequence.

The game's own instructions (`Z`, then `Y` at "Do you want instructions (Y/N) [N]?", Enter at every `[Pause]`) are in
[GAME_INSTRUCTIONS.md](GAME_INSTRUCTIONS.md).

## Command menu (`?` at the Command prompt)
```
                            Global Commands
                            =-=-=-=-=-=-=-=
  <`> Fed. Comm-Link    <'> Sub-Space Radio  <=> Hailing Frequencies
  <#> Who's Playing     <*> List All Globals </> Quick-stats
         Navigation            Computer              Tactical
         =-=-==-=-=            =-=--=-=              =-=--=-=
  <D> Re-Display Sector <C> Onboard Computer <A> Attack Enemy Ship
  <P> Port and Trade    <X> Transporter Pad  <E> Sub-space EtherProbe
  <M> Move to a Sector  <I> Ship Information <F> Take or Leave Fighters
  <L> Land on a Planet  <T> Corporate Menu   <G> Show Deployed Fighters
  <S> Long Range Scan   <U> Use Genesis Torp <H> Handle Space Mines
  <R> Release Beacon    <J> Jettison Cargo   <K> Show Deployed Mines
  <W> Tow SpaceCraft    <B> Interdict Ctrl   <O> Starport Construction
  <N> Move to NavPoint  <!> Main Menu Help   <Y> Set NavPoints
  <Q> Quit and Exit     <Z> TradeWars Docs   <V> View Game Status
```

## Computer menu (`C`, then `?`)
```
  -=-   Navigation   -=-  -=-      Misc      -=-   -=-   Displays   -=-
  <F> Course Plotter      <A> Make Announcement    <C> View Ship Catalog
  <I> Inter Sector Warps  <B> Begin Self Destruct  <D> Scan Daily Log
  <K> Your Known Universe <N> Personal Settings    <E> Evil Trader Class
  <R> Port Report         <O> Change Ship Settings <G> Good Trader Class
  <U> T-warp preference   <P> Fire Photon Missile  <H> Alien Trader Rank
  <V> Avoid Sectors       <M> Read Your Mail       <J> Planetary Specs
  <X> List Current Avoids <S> Send Mail            <L> List Trader Rank
  -=-      Other     -=-  <T> Current Ship Time    <Y> Personal Planets
  <!> Computer Help       <W> Use Mine Disruptor   <Z> Active Ship Scan
  <Q> Exit Computer                                <;> Scan Current Ship
```

### Make the ship flown now corporate (`C`, `O`, Enter, `C`)
```
Computer command [...]? O
Your Ship's password is the only protection you have ... Your last password was :
Enter a new password (up to 10 chars) :        <- Enter (blank: no password)
Password changed to :
Should this be a (C)orporate ship or (P)ersonal ship? C
Computer command [...]?                        <- Q to leave the computer
```
Used by `MtcGameCommandSender.MakeShipCorporateAsync`: an owner boards its old personal shuttle, makes it corporate and
boards back; the CEO's fleet housekeeping tows and sells it.

## Corporate menu (`T`, then `?`)
```
Corp Menu
  <D> Display Corporations    <X> Leave Your Corporation
  <J> Join a Corporation      <L> List Corporate Planets
  <M> Make a New Corporation  <!> Corporation Help
  <Q> QUIT Corp Menu          <A> Show Corporate Assets
  -- (Corporations Only) --       & Member Locations
  <C> Credit Transfer         <T> Send Corporate Memo
  <F> Fighter Transfer          - C.E.O.s  Only -
  <H> Mine Transfer           <P> Corporate Security
  <S> Shields Transfer        <R> Drop Corporate Member
```

## Planet menu (land with `L`, then `?` at "Planet command (?=help) [D]")
```
  <A> Take All Products
  <C> Enter Citadel
  <D> Display Planet
  <M> Change Military Levels
  <O> Claim Ownership of
        this planet
  <P> Change Population Lvls
  <S> Load/Unload Colonists
  <T> Take or Leave Product
  <Z> Try to Destroy Planet
  <!> Planetary Help
  <Q> Leave this Planet
```

## Citadel menu (`C` from the planet, then `?` at "Citadel command (?=help)")
```
  <B> Transporter Control      <N> Interdictor Control
  <C> Engage Ship's Computer   <P> Planetary TransWarp
  <D> Display Traders Here     <R> Remain here overnight
  <E> Exchange Trader Ships    <S> Scan this sector
  <G> Shield Generator Control <T> Treasury Fund Transfers
  <I> Personal Info            <U> Upgrade Citadel
  <L> Quasar Cannon R-Level    <V> Evict the other Traders
  <M> Military Reaction Level  <X> Corporation Menu
  <!> Citadel Help             <Q> Leave the Citadel
```

## Hardware Emporium (StarDock, `P` then the Emporium): live menu (read 2026-12-06)
```
<A> Atomic Detonators     <L> Limpet Tracking Mines
<B> Marker Beacons        <M> Space Mines
<C> Corbomite Devices     <P> Photon Missiles
<D> Cloaking Devices      <R> Long Range Scanners (Density or Holo, asked next)
<E> SubSpace Ether Probes <S> Mine Disruptors
<F> Planet Scanners       <T> Genesis Torpedoes
                          <W> TransWarp Drives
                          <Y> Psychic Probes
<!> Hardware Emporium Help   <Q> Leave the Emporium
```
Note: the bot's `D` (Density scanner) is not the top-level `D`: it is answered inside the `R` Long Range Scanners menu.

## Hardware Emporium: `W` TransWarp Drives
```
Type 1:  TransWarp a single ship, costs 100,000 credits
Type 2:  TransWarp your ship plus a ship in tow, costs 130,000 credits
Upgrade Type 1 to Type 2, costs 70,000 credits
```
A captured hull takes a drive too (Gold Hammer, the corp's D'Kora Marauder, was fitted with a Type 2 on 2026-12-02).

## Dialog notes
- Sub-menu prompts are full lines ending "(?=Help)?" / "(?=help)"; the game can print a partial copy first ("Computer
  command [TL"). Answer only the complete prompt: a stray `Q` that reaches the main Command prompt asks
  "<Quit> Confirmed? (Y/N)?" (every MTC dialog's quit guard answers N).
- StarDock's menus (Shipyards, Hardware Emporium, Galactic Bank, FedPolice) and the Class 0 port menu are still to be
  surveyed from StarDock.

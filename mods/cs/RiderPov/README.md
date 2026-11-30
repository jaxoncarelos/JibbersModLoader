# Rider POV

First person through the rider's own eyes. F8 switches it on and off (rebind it in Options > Mods).

Read [`RiderPovMod`](RiderPovMod.cs) for the settings and game hook, then
[`GazeDirector`](GazeDirector.cs) for every decision. [`Terrain`](Terrain.cs) reads the slope, jumps
and rails with ray casts. [`OneEuroFilter`](OneEuroFilter.cs) steadies the body. The
[`Integration`](Integration) folder holds the Unity adapters: bones, ray casts and camera.

## How it works

### What the eyes look at

Each row follows eye-tracking studies of skiers and freestyle coaching (sources below).

| Situation | The eyes look at | Why |
| --- | --- | --- |
| Riding | Your line, `look_ahead` (1.2 s) ahead, with the head held `look_down` (12°) under it so the ski tips show at the bottom of the view. | Expert slalom skiers look a gate or two ahead, and beginners at the snow in front of them (Decroix et al., 2017). Drone and bike slalom pilots fixate the next gate about 1.5 s out. |
| Winding up | The takeoff and the horizon, held while the shoulders wind up under the eyes. | Coaches: keep the head up and eyes on the takeoff, not on the ground. |
| Jump ahead | The lip, then the landing as you go up the takeoff. | "As you approach the jump, scan the takeoff. As you go up the takeoff, scan for your landing." |
| Rail or box | Its far end from before you get on, then the landing as you come off. | Coaching is consistent: look at the far end, not at your feet. |
| Spins and corks | The view turns exactly as far as your body does, and the landing paces it: the turning slows while the landing passes through the picture and speeds up while it's behind you, but never stops or reverses. In real life the eyes hold the landing and then snap round, and vision is suppressed during the snap. On a screen there is no such suppression, so the hold-and-snap read as extra spinning: a dub cork 900 felt like a 2100. A spin counts from the moment the body really turns, often on the snow before takeoff (over about 200°/s; wind-ups turn at 100–140°/s). | "You'll quickly be able to see your landing over your shoulder"; "keep your eyes and upper body still, focused on the landing, but continue your spin with your hips." |
| Flips | The world turns over: a neck bends far less forwards and back than it turns. The landing is found as it comes back into view. | "Tilt your head slightly back until you spot your landing"; the flip comes from the hips. |
| Opening up | The landing in the last half second, over the shoulder if you land switch. | |
| Landing | The landing zone a moment ahead of touchdown, not the snow under your feet. | Looking down at landing is the classic backseat mistake. |
| Riding switch | Over one shoulder, with the upper back turned, up to 135°. It's the same shoulder for the whole run, decided by your hips. | Pick the shoulder you naturally spin from and turn the torso with the head. Quick head flicks between sides cost balance. |

### How it moves

The shoulders set the frame. A second-order rotation filter removes the ragdoll's shake but follows a
steady spin without lag. The head turns from the shoulders and the eyes from the head (eye-head
coordination: Guitton and Volle, 1987; Freedman, 2008):

- **Reflexes:** the eyes hold a spot while the body moves (vestibulo-ocular reflex), and the neck
  partly holds the head (vestibulocollic reflex). Both ease off near the end of their range.
- **Head and eyes:** springs with a top speed and a top acceleration. They only move quickly towards
  something in view, and return at an easy pace once it's gone.
- **Modes:** every mode (in the air, riding switch, spinning, opening up, the target being in view) is
  a weight that fades in and out. Nothing switches from one frame to the next.
- **Inertia:** last of all, the view has a real head's inertia. Its turning rate can change by at
  most about 5,000°/s², roughly a real head's peak acceleration in a fast turn, so whatever happens
  upstream the picture can't jolt. Meta's VR comfort guidance asks for exactly this: no sudden
  accelerations or direction changes.

### Measuring the rider

- **Ray casts** skip anything under the rider's own character object (skis, poles and body), not
  just the scene root. Air time is measured from the feet and hips, never the head.
- **Crashing** means lying on the snow (head down at it and body flat) for half a second. The game's
  camera only takes over then if you switch "Third person while crashing" on.
- **Landings** are the ballistic arc of the hips, fitted to the flight so far. The fit also measures
  the game's gravity.
- **Rails** are narrow objects under your feet or on your line.

### Flight recorder

While the POV is on, the last two minutes are written to
`JibbersMods/diagnostics/rider_pov_trace.csv` every 15 s and whenever the view stops. Each row holds
what was measured on the rider (bones, clearance, head height, what's under the feet, self hits) and
what the view did (modes, head and eye angles, target, camera). This is how the mod is tuned against
the real game rather than a simulated rider.

### Checked against the real game

`RealRideTests` replays 15 s recorded in the game, including a dub cork 900, through the director. Each
trick is measured from half a second before takeoff to half a second after landing. The view's net
rotation about the spin axis must stay within 12% over the body's (a little under is fine) and its
frame-by-frame path within 20%; the view's turning may never change faster than 9,000°/s². On the
two-minute recording all 19 jumps pass:

| Trick | Body turned (net) | View turned (net) |
| --- | --- | --- |
| Dub cork 900 | 975° | 912° |
| Big spin | 1,189° | 1,270° |
| 180 starting from a slide | 326° | 355° |

Before this, the same dub cork 900 turned the view 1,509° along its path.

### In the tests

Spinning and flipping riders built from easing rotations, with the ragdoll's shake added:

| Trick | Landing in the picture | Peak change in turning rate |
| --- | --- | --- |
| Backflip | 62% | about 5,150°/s² |
| 720 | 67% | about 5,150°/s² |
| 1080 | 64% | about 5,150°/s² |
| Dub 12 (lands switch) | 60% | about 5,150°/s² |

Sources:

- Decroix et al. 2017, "Expert – non-expert differences in visual behaviour during alpine slalom skiing" ([PubMed](https://pubmed.ncbi.nlm.nih.gov/28846855/))
- [Backcountry Access: how to throw a 360 on skis](https://backcountryaccess.com/en-us/blog/p/backcountry-ski-tricks-101-backcountry-360-skis)
- [US Sports Camps: 540s and 720s](https://www.ussportscamps.com/tips/how-to-spin-540s-and-720s-on-skis)
- [Freeskier: backflip tips](https://www.freeskier.com/backy-academy)
- [Trick Tips: 50-50 on skis](https://www.trick-tips.com/skiing/50-50-on-skis)
- [welove2ski: how to ski switch](https://welove2ski.com/ski-skills-how-to-ski-switch/)
- [Meta: VR comfort guidance](https://developers.meta.com/horizon/design/comfort/)

## Build and test

```powershell
dotnet build mods/cs/RiderPov -c Release -p:JibbersNoInstall=true
dotnet run --project mods/cs/RiderPov.Tests -c Release -p:JibbersNoInstall=true
```

The tests ride a small fake map: flat snow, a slope, a kicker, a straight rail and a down rail. They
cover:

- a backflip turning the world over, and a 1080 and a dub 12 bringing the landing back into the picture each turn;
- a real recorded ride (dub cork 900 and a big spin): the view turning as far as the body, and no jolts;
- the view never racing ahead of the body, and passing in front of the face, never behind;
- the ski tips showing while riding;
- winding up for a spin not moving the eyes, and crouching not counting as a crash;
- body shake being steadied;
- no jolt in any situation: a bumpy slope that keeps grazing the in-the-air threshold, carving, switch carving, a wind-up into a 720, a 1080, a backflip, a dub 10 and a rail, all with ragdoll shake;
- switch carves holding one shoulder;
- a level horizon while leaning into a carve;
- a kicker, a rail approach and slide;
- crashing, the gravity estimate and the ray-cast budget.

`rider_pov.status` reports the phase, the predicted landing, the rail end and the measured gravity.

Hank Mod Pack's play cameras and the FPV drone also drive the camera. Use one at a time. The drone
switches the game to its orbit camera, and Rider POV steps aside whenever the game isn't on its
follow camera.

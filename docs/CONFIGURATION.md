# Configuration

Use F1 with BepInEx Configuration Manager, or edit `BepInEx/config/local.al.collisionplus.cfg` while the game is closed. Existing settings migrate automatically to the English section names.

| Setting | Default | Purpose |
| --- | --- | --- |
| `Enabled` | true | Enable added collision. Turning it off restores the original breast physics settings. |
| `BreastAbdomen` | true | Enable abdomen contact, including pregnancy belly inputs. |
| `BreastBody` | true | Enable contact with arms, palms, legs, and other characters' breasts. |
| `BreastGround` | true | Enable contact with nearby support surfaces. |
| `BreastHair` | true | Enable one-way contact from breasts to hair. |
| `BreastRootCapsuleRadiusScale` | 1 | Scale the first capsule, whose rear cap aligns with `bust01`. |
| `BreastMidCapsuleRadiusScale` | 1 | Scale the second capsule, which runs from `bust02` to `bust03`. |
| `BreastTipSphereRadiusScale` | 1 | Scale the sphere between `bust03` and the accessory attachment point. |
| `CollisionLimitHeightRatio` | 0.06 | Cap combined contact correction as a fraction of character height. Zero or less disables the cap. |
| `BreastGroundMinNormalY` | 0.35 | Minimum upward component of a support surface normal. |
| `MaxCharacters` | 4 | Maximum number of loaded high-detail characters to process. Zero or less disables added collision. |
| `GroundLayerMask` | -5 | Unity layer mask used for ground queries. |
| `EnableLogging` | false | Enable native spring, contact, and runtime error logging. |
| `Diagnostics` | false | Record detailed traces every five seconds when `EnableLogging` is on. |
| `ShowStatusOverlay` | false | Show native collision status. |

Radius scales use the measured body radius at 1.0. Set a scale to zero or less to disable that collider.

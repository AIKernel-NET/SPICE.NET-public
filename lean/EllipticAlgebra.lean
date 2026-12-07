import Lean

namespace SpiceNet

open Lean.Grind

/-- The factored radicand used for the elliptic minor-axis ratio. -/
theorem minorAxisRadicand {R : Type} [CommRing R] (e : R) :
    (1 - e) * (1 + e) = 1 - e * e := by
  grind

/-- Algebraic substitution in the radius factor. The cosine double-angle
    identity is an explicit hypothesis; this theorem only checks the algebra. -/
theorem radiusFactor {R : Type} [CommRing R] (e c s : R)
    (halfAngle : c = 1 - 2 * (s * s)) :
    1 - e * c = (1 - e) + 2 * e * (s * s) := by
  grind

end SpiceNet

import Lean

namespace SpiceNet

open Lean.Grind

/-- Transform midnight DUT1 values to UT1 minus TAI before linear interpolation,
    then undo the left-day TAI offset. A leap changes the right-day offset by j. -/
theorem interpolateDut1 {R : Type} [CommRing R] (a b w atLeft j : R) :
    (a - atLeft) + w * ((b - (atLeft + j)) - (a - atLeft)) + atLeft =
      a + w * ((b - a) - j) := by grind

/-- Algebraic separation of whole-day turns from the noon-based GMST expression.
    The periodicity of physical rotations and the floating-point reduction are separate obligations. -/
theorem gmstMidnightShift {R : Type} [CommRing R] (base noon wholeDay elapsed correction : R) :
    (base + noon) + (wholeDay - noon + elapsed) + correction =
      wholeDay + (base + elapsed + correction) := by grind

end SpiceNet

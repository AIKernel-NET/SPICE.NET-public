import Lean

namespace SpiceNet

open Lean.Grind

/-- TIME-ALG-01: translating an integer coordinate origin is reversible. -/
theorem timeOffsetRoundTrip (t offset : Int) : (t + offset) - offset = t := by omega

/-- TIME-ALG-03: a converged, integer-picosecond fixed point inverts the forward map exactly.
    The correction may be any deterministic integer-valued function. -/
theorem tdbFixedPointRoundTrip (tt tdb : Int) (offset : Int → Int)
    (fixed : tdb = tt + offset tdb) : tdb - offset tdb = tt := by omega

/-- TIME-ALG-04: floor nanoseconds and the nonnegative remainder recover even negative epochs. -/
theorem splitPicoseconds (p : Int) : (p / 1000) * 1000 + p % 1000 = p := by omega

/-- TIME-ALG-05: the two branches used to normalize a truncating quotient and signed remainder. -/
theorem normalizePicoseconds (p q r : Int) (parts : p = q * 1000 + r)
    (lower : -1000 < r) (upper : r < 1000) :
    let n := if r < 0 then q - 1 else q
    let sub := if r < 0 then r + 1000 else r
    p = n * 1000 + sub ∧ 0 ≤ sub ∧ sub < 1000 := by
  by_cases neg : r < 0 <;> simp [neg] <;> omega

/-- TLE-ALG-01: one 10⁻⁸ nominal day is exactly 8640 .NET 100 ns ticks. -/
theorem tleDayFractionTicks (f : Nat) : (f * 8640) * 100000000 = f * 864000000000 := by omega

/-- TIME-ALG-02: the inserted UTC second and following midnight are adjacent TAI labels.
    d counts days from a common origin, and k denotes nanoseconds in one second. -/
theorem leapMidnight (d offset k : Int) :
    ((d + 1) * 86400 + (offset + 1)) * k - ((d * 86400 + 86400) + offset) * k = k := by
  grind

/-- GEO-ALG-01: ellipsoidal height projected onto the local surface normal. -/
theorem projectedHeight {R : Type} [CommRing R] (n h c s e2 : R)
    (unit : c * c + s * s = 1) :
    (n + h) * c * c + (n * (1 - e2) + h) * s * s - n * (1 - e2 * (s * s)) = h := by
  grind

/-- GEO-ALG-02: eccentricity squared as a product in the flattening. -/
theorem flatteningEccentricity {R : Type} [CommRing R] (f : R) :
    1 - (1 - f) * (1 - f) = f * (2 - f) := by grind

/-- GEO-ALG-03: eliminate height in the independent inverse check, with u = tan φ. -/
theorem eliminateHeight {R : Type} [CommRing R] (n h e2 c s u : R) (tangent : c*u = s) :
    ((n+h)*c)*u - e2*n*s = (n*(1-e2)+h)*s := by grind

/-- POINT-ALG-01: projecting a planar radius along a unit direction preserves squared distance. -/
theorem rectangularRadiusSquared {R : Type} [CommRing R] (rho z c s : R)
    (unit : c * c + s * s = 1) :
    (rho*c)*(rho*c) + (rho*s)*(rho*s) + z*z = rho*rho + z*z := by grind

/-- POINT-ALG-02: changing latitude to colatitude twice restores the original angle. -/
theorem latitudeComplement {R : Type} [CommRing R] (quarterTurn angle : R) :
    quarterTurn - (quarterTurn - angle) = angle := by grind

namespace PointOutput

/-- Representative bit patterns for finite binary64 coordinates after rounding. -/
def zeroBits (bits : UInt64) : UInt64 :=
  if bits = 0x8000000000000000 then 0 else bits

def longitudeBits (pole : Bool) (bits : UInt64) : UInt64 :=
  if pole then 0
  else if bits = 0xc00921fb54442d18 then 0x400921fb54442d18
  else zeroBits bits

/-- POINT-REP-01: resolving the sign of a zero component is idempotent. -/
theorem zeroIdempotent (bits : UInt64) : zeroBits (zeroBits bits) = zeroBits bits := by
  by_cases h : bits = 0x8000000000000000 <;> simp [zeroBits, h]

/-- POINT-REP-02: selecting longitude representatives twice gives the same bits. -/
theorem longitudeIdempotent (pole : Bool) (bits : UInt64) :
    longitudeBits pole (longitudeBits pole bits) = longitudeBits pole bits := by
  cases pole <;> by_cases h : bits = 0xc00921fb54442d18 <;>
    by_cases z : bits = 0x8000000000000000 <;> simp [longitudeBits, zeroBits, h, z]

end PointOutput

/-- PRE-ALG-01: evaluation order of a cubic precession angle. -/
theorem precessionHorner {R : Type} [CommRing R] (a b c t : R) :
    a*t + b*t*t + c*t*t*t = t*(a + t*(b + t*c)) := by grind

/-- NUT-ALG-01: either grouping of a Neumaier correction restores the same exact sum. -/
theorem nutationCompensation {R : Type} [CommRing R] (s x t : R) :
    t + ((s - t) + x) = s + x ∧ t + ((x - t) + s) = s + x := by
  constructor <;> grind

end SpiceNet

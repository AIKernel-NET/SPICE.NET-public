import Std

namespace SpiceNet.OrbitalChunks

/-- Adjacent logical output slices with ordered, nonoverlapping bounds cannot own the same index. -/
theorem slicesDisjoint {left length right index : Nat}
    (ordered : left + length ≤ right) (inLeft : index < left + length) : ¬right ≤ index := by
  omega

/-- Applying the same pure function to adjacent input slices and joining in logical order preserves every value. -/
theorem mapJoined {α β : Type} (f : α → β) (left right : List α) :
    (left ++ right).map f = left.map f ++ right.map f := by
  simp

end SpiceNet.OrbitalChunks

import Std

namespace SpiceNet.Windows

/-- Model endpoints by their order ranks; equal coordinates have the same rank. -/
def inside (lo hi x : Int) : Prop := lo ≤ x ∧ x ≤ hi

theorem intersection (a b c d x : Int) :
    inside (max a c) (min b d) x ↔ inside a b x ∧ inside c d x := by
  unfold inside
  omega

theorem overlappingUnion {a b c d x : Int} (ordered : a ≤ c) (overlap : c ≤ b) :
    inside a (max b d) x ↔ inside a b x ∨ inside c d x := by
  unfold inside
  omega

end SpiceNet.Windows

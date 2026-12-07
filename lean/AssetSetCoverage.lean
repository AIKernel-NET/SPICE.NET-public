import Std

namespace SpiceNet.AssetSets

/-- Closed UTC tick intervals for a verified set. -/
def covers (ranges : List (Int × Int)) (tick : Int) : Prop :=
  ∀ range ∈ ranges, range.1 ≤ tick ∧ tick ≤ range.2

theorem outsideMemberRejects {ranges : List (Int × Int)} {range : Int × Int} {tick : Int}
    (member : range ∈ ranges) (outside : tick < range.1 ∨ range.2 < tick) :
    ¬ covers ranges tick := by
  intro accepted
  have bounds := accepted range member
  omega

theorem endpointsCoverSegment {ranges : List (Int × Int)} {first last tick : Int}
    (startOk : covers ranges first) (endOk : covers ranges last)
    (lower : first ≤ tick) (upper : tick ≤ last) : covers ranges tick := by
  intro range member
  have a := startOk range member
  have b := endOk range member
  omega

end SpiceNet.AssetSets

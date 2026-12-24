import SwiftUI

struct Blossom: Shape {
    var angle = Angle.zero
    var wall = BlossomWall()
    var radius = 0.0
    var petals = 1.0

    func path(in rect: CGRect) -> Path {
        let points = wall.contour(width: rect.width, height: rect.height, radius: radius, petals: petals,
                                  rotation: angle.radians)
        guard !points.isEmpty else { return Path() }
        var path = Path()
        path.addLines(points)
        path.closeSubpath()
        return path.offsetBy(dx: rect.minX, dy: rect.minY)
    }
}

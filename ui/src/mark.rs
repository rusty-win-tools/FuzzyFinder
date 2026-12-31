type Segment = (i16, i16, i16, i16);

pub(super) fn design(_name: &str) -> ([u8; 3], &'static [Segment]) {
    let color = [255, 186, 110];
    let lines: &[Segment] = &[
        (11, 28, 14, 19),
        (14, 19, 21, 13),
        (21, 13, 30, 12),
        (30, 12, 38, 15),
        (38, 15, 44, 22),
        (44, 22, 45, 31),
        (45, 31, 41, 39),
        (41, 39, 34, 44),
        (34, 44, 25, 45),
        (25, 45, 16, 40),
        (16, 40, 11, 33),
        (11, 33, 11, 28),
        (41, 41, 54, 54),
        (18, 29, 23, 29),
        (23, 29, 27, 23),
        (27, 23, 31, 34),
        (31, 34, 35, 28),
        (35, 28, 38, 28),
    ];
    (color, lines)
}

pub fn pixels(name: &str) -> Vec<u8> {
    let (color, lines) = design(name);
    let mut pixels = Vec::with_capacity(64 * 64 * 4);
    for y in 0..64 {
        for x in 0..64 {
            let (x, y) = (x as f32, y as f32);
            let outside = (x - x.clamp(14., 49.)).hypot(y - y.clamp(14., 49.)) > 14.;
            let distance = lines
                .iter()
                .map(|&(x1, y1, x2, y2)| {
                    let (a, b) = (x - x1 as f32, y - y1 as f32);
                    let (dx, dy) = ((x2 - x1) as f32, (y2 - y1) as f32);
                    let p = ((a * dx + b * dy) / (dx * dx + dy * dy)).clamp(0., 1.);
                    (a - dx * p).hypot(b - dy * p)
                })
                .fold(64., f32::min);
            let coverage = (2.65 - distance).clamp(0., 1.);
            for (bg, fg) in [17u8, 26, 40].iter().zip(color) {
                pixels.push((*bg as f32 * (1. - coverage) + fg as f32 * coverage) as u8);
            }
            pixels.push(if outside { 0 } else { 255 });
        }
    }
    pixels
}

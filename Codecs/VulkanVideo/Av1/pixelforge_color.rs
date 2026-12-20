use crate::decoder::av1::{obu::{iter_obus, ObuType}, sequence::parse_sequence_header};
use crate::error::Result;

/// Read the most recent sequence color information in a complete AV1 sample.
pub fn haishin_av1_color(data: &[u8]) -> Result<Option<[u8; 4]>> {
    let mut result = None;
    for obu in iter_obus(data) {
        let obu = obu?;
        if obu.header.obu_type == ObuType::SequenceHeader {
            let sequence = parse_sequence_header(obu.payload)?;
            let color = sequence.color_config;
            result = Some([u8::from(color.color_range), color.color_primaries,
                color.transfer_characteristics, color.matrix_coefficients]);
        }
    }
    Ok(result)
}

"""Inspect exported figure files before delivery.

Pure standard library: PDF font embedding / Type3 detection and PNG pixel size / DPI.
Used by ``academic_preflight`` to fill QA23 (export format & effective resolution) and QA24
(PDF font embedding and type) from the exported file.
"""

import re
import struct
from pathlib import Path

__all__ = ['ExportCheckError', 'inspect_export']


class ExportCheckError(ValueError):
    """Raised when an export file is missing or cannot be parsed."""


def _inspect_pdf(data):
    fonts = sorted({match.decode('latin-1')
                    for match in re.findall(rb'/BaseFont\s*/([A-Za-z0-9+\-_,#]+)', data)})
    has_type3 = bool(re.search(rb'/Subtype\s*/Type3\b', data))
    embedded = any(marker in data for marker in (b'/FontFile', b'/FontFile2', b'/FontFile3'))
    page_mm = None
    box = re.search(rb'/MediaBox\s*\[([^\]]+)\]', data)
    if box:
        try:
            numbers = [float(token) for token in box.group(1).split()[:4]]
            if len(numbers) == 4:
                page_mm = [round(abs(numbers[2] - numbers[0]) * 25.4 / 72.0, 1),
                           round(abs(numbers[3] - numbers[1]) * 25.4 / 72.0, 1)]
        except ValueError:
            page_mm = None
    return {
        'format': 'pdf',
        'fonts': fonts,
        'fonts_embedded': embedded,
        'has_type3': has_type3,
        'page_mm': page_mm,
    }


def _inspect_png(data, placed_width_mm=None):
    if data[:8] != b'\x89PNG\r\n\x1a\n':
        raise ExportCheckError('Not a PNG file (bad signature).')
    width = height = None
    phys_dpi = None
    offset = 8
    while offset + 8 <= len(data):
        length = struct.unpack('>I', data[offset:offset + 4])[0]
        chunk_type = data[offset + 4:offset + 8]
        chunk = data[offset + 8:offset + 8 + length]
        offset += 12 + length
        if chunk_type == b'IHDR' and len(chunk) >= 8:
            width, height = struct.unpack('>II', chunk[:8])
        elif chunk_type == b'pHYs' and len(chunk) >= 9:
            px_per_unit, _, unit = struct.unpack('>IIB', chunk[:9])
            if unit == 1:
                phys_dpi = round(px_per_unit * 0.0254, 2)
        elif chunk_type == b'IEND':
            break
    if width is None or height is None:
        raise ExportCheckError('PNG has no IHDR dimensions.')
    effective = None
    if placed_width_mm is not None and placed_width_mm > 0:
        effective = round(width / (float(placed_width_mm) / 25.4), 1)
    return {
        'format': 'png',
        'pixel_size': [width, height],
        'dpi': phys_dpi,
        'effective_dpi': effective,
    }


def inspect_export(path, placed_width_mm=None):
    """Return a JSON-serializable description of an exported PDF or PNG file."""
    target = Path(path)
    if not target.is_file():
        raise ExportCheckError('Export file not found: %s' % target)
    data = target.read_bytes()
    suffix = target.suffix.lower()
    if suffix == '.pdf':
        return _inspect_pdf(data)
    if suffix == '.png':
        return _inspect_png(data, placed_width_mm)
    return {'format': suffix.lstrip('.'), 'note': 'only PDF and PNG are parsed'}


def export_qa_spec(info, placed_width_mm=None):
    """Turn an :func:`inspect_export` result into the QA ``spec.export`` block."""
    export = {'format': info.get('format')}
    if info.get('effective_dpi') is not None:
        export['effective_dpi'] = info['effective_dpi']
        export['dpi'] = info['effective_dpi']
    if info.get('pixel_size') is not None:
        export['pixel_size'] = info['pixel_size']
    if placed_width_mm is not None:
        export['placed_width_mm'] = placed_width_mm
    if info.get('format') == 'pdf':
        export['pdf'] = {
            'fonts': info.get('fonts', []),
            'fonts_embedded': info.get('fonts_embedded'),
            'has_type3': info.get('has_type3'),
        }
    return export

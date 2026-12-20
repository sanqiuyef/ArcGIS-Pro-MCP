"""Pre-export academic cartography QA checker - 24 rules.

``run_map_qa`` evaluates the 24 rules of the academic cartography QA table against a figure
specification and optional layout metadata.  Pure standard library; it imports no ArcPy and
runs offline as well as inside the embedded GeoCarto engine.

Status vocabulary
-----------------
``pass`` / ``warn`` / ``fail``  - checked
``unknown``                     - data missing, nothing was verified
``not_applicable``              - the rule does not apply to this figure
``manual``                      - requires human review (e.g. map compliance)
"""

import math
import re

__all__ = ['QA_RULES', 'run_map_qa', 'format_qa_markdown', 'check_series_consistency']

QA_RULES = (
    {'id': 'QA01_FINAL_WIDTH', 'name': '最终图幅宽度', 'severity': 'error'},
    {'id': 'QA02_MIN_FONT_SIZE', 'name': '最终印刷字号', 'severity': 'error'},
    {'id': 'QA03_FONTS', 'name': '中英文字体', 'severity': 'error'},
    {'id': 'QA04_TITLE_PLACEMENT', 'name': '图题位置', 'severity': 'error'},
    {'id': 'QA05_TEXT_OVERFLOW', 'name': '图中文字溢出', 'severity': 'error'},
    {'id': 'QA06_LEGEND_OVERFLOW', 'name': '图例内容溢出', 'severity': 'error'},
    {'id': 'QA07_ELEMENT_IN_BOUNDS', 'name': '图面元素越界', 'severity': 'error'},
    {'id': 'QA08_BROKEN_SOURCES', 'name': '地图数据源断链', 'severity': 'error'},
    {'id': 'QA09_MAP_FRAME_REFERENCE', 'name': '地图框与引用地图', 'severity': 'error'},
    {'id': 'QA10_BREAKS_VALID', 'name': '分级断点合法', 'severity': 'error'},
    {'id': 'QA11_LEGEND_SYMBOL_MATCH', 'name': '图例与实际符号对应', 'severity': 'error'},
    {'id': 'QA12_CLASS_COLOR_MATCH', 'name': '分类颜色与类别对应', 'severity': 'error'},
    {'id': 'QA13_UNIT_PRECISION', 'name': '单位及数值精度', 'severity': 'error'},
    {'id': 'QA14_SCALEBAR_FRAME', 'name': '比例尺与地图框对应', 'severity': 'error'},
    {'id': 'QA15_CRS_NOTE', 'name': '坐标系及投影注记', 'severity': 'error'},
    {'id': 'QA16_PANEL_LABELS', 'name': '多面板编号完整', 'severity': 'error'},
    {'id': 'QA17_SERIES_EXTENT', 'name': '系列图范围一致', 'severity': 'error'},
    {'id': 'QA18_SERIES_BREAKS_COLORS', 'name': '系列图断点与颜色一致', 'severity': 'error'},
    {'id': 'QA19_COMPLIANCE', 'name': '数据来源及地图公开合规', 'severity': 'error'},
    {'id': 'QA20_FILL_RATIO', 'name': '研究区填充率', 'severity': 'error'},
    {'id': 'QA21_AUX_OCCLUSION', 'name': '辅助元素遮挡', 'severity': 'error'},
    {'id': 'QA22_COLOR_VISION', 'name': '灰度与色觉可辨性', 'severity': 'warning'},
    {'id': 'QA23_EXPORT_RESOLUTION', 'name': '导出格式与有效分辨率', 'severity': 'error'},
    {'id': 'QA24_PDF_FONTS', 'name': 'PDF 字体嵌入与类型', 'severity': 'error'},
)

_STATUSES = ('pass', 'warn', 'fail', 'unknown', 'not_applicable', 'manual')
_CJK_RE = re.compile('[\u4e00-\u9fff]')
_PANEL_PREFIX_RE = re.compile(r'^\s*[(（]([a-zA-Z])[)）]\s*')
_EPS = 1e-9

_CJK_FONT_TOKENS = (
    'simsun', 'simhei', '宋体', '黑体', 'yahei', '微软雅黑', 'kaiti', '楷体',
    'fangsong', '仿宋', 'dengxian', '等线', 'song', 'hei', '华文', '方正',
)
_LATIN_FONT_TOKENS = ('times new roman', 'times', 'latin', 'arial', 'helvetica', 'calibri')
_CHINESE_FONT_TOKENS = _CJK_FONT_TOKENS + ('song', 'hei')
_AUXILIARY_TOKENS = (
    'legend', 'locator', 'inset', 'scale', 'north', 'title',
    '图例', '区位', '比例尺', '指北针', '标题',
)
_OVERFLOW_KEYS = ('is_overflowing', 'isOverflowing', 'overflowing')


# ---------------------------------------------------------------------------
# small helpers
# ---------------------------------------------------------------------------

def _first(spec, names, default=None):
    for name in names:
        if name in spec and spec[name] is not None:
            return spec[name]
    return default


def _is_number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def _is_int(value):
    return isinstance(value, int) and not isinstance(value, bool)


def _nonempty_text(value):
    return isinstance(value, str) and bool(value.strip())


def _valid_rgb(value):
    return (isinstance(value, (list, tuple)) and len(value) == 3
            and all(_is_int(channel) and 0 <= channel <= 255 for channel in value))


def _number_text(value):
    if float(value).is_integer():
        return str(int(value))
    return ('%g' % value)


def _main_title(spec):
    title = _first(spec, ('title', 'main_title'))
    if title is None:
        titles = spec.get('titles')
        if isinstance(titles, (list, tuple)) and titles:
            title = titles[0]
    return title


def _as_text_values(value):
    if value is None:
        return []
    if isinstance(value, str):
        return [value]
    if isinstance(value, dict):
        values = []
        for item in value.values():
            values.extend(_as_text_values(item))
        return values
    if isinstance(value, (list, tuple, set)):
        values = []
        for item in value:
            values.extend(_as_text_values(item))
        return values
    return []


def _iter_display_texts(spec):
    scalar_keys = ('title', 'main_title', 'legend_title', 'source_note', 'crs_note',
                   'data_source', 'source', 'crs')
    for key in scalar_keys:
        if _nonempty_text(spec.get(key)):
            yield key, spec[key]
    list_keys = ('titles', 'legend_titles', 'class_labels', 'labels', 'texts')
    for key in list_keys:
        for index, text in enumerate(_as_text_values(spec.get(key))):
            if _nonempty_text(text):
                yield '%s[%d]' % (key, index), text
    unique_values = spec.get('unique_values')
    if isinstance(unique_values, (list, tuple)):
        for index, item in enumerate(unique_values):
            if isinstance(item, (list, tuple)) and len(item) >= 2 and _nonempty_text(item[1]):
                yield 'unique_values[%d]' % index, item[1]
            elif isinstance(item, dict) and _nonempty_text(item.get('label')):
                yield 'unique_values[%d]' % index, item['label']


def _font_values(spec):
    values = []
    for key in ('font', 'font_name', 'font_family', 'latin_font', 'chinese_font',
                'font_zh', 'font_en', 'fonts'):
        value = spec.get(key)
        if isinstance(value, str):
            if value.strip():
                values.append(value.strip().lower())
        elif isinstance(value, dict):
            for item in value.values():
                if isinstance(item, str) and item.strip():
                    values.append(item.strip().lower())
        elif isinstance(value, (list, tuple)):
            for item in value:
                if isinstance(item, str) and item.strip():
                    values.append(item.strip().lower())
    return values


def _element_dicts(layout_meta):
    """Element dictionaries from either the inspect_layout list or a {name: rect} map."""
    raw = layout_meta.get('elements') if isinstance(layout_meta, dict) else None
    if isinstance(raw, list):
        return [item for item in raw if isinstance(item, dict)]
    if isinstance(raw, dict):
        out = []
        for name, value in raw.items():
            if isinstance(value, dict):
                item = dict(value)
                item.setdefault('name', name)
                out.append(item)
        return out
    return []


def _element_rects(layout_meta):
    raw = layout_meta.get('elements') if isinstance(layout_meta, dict) else None
    if isinstance(raw, dict):
        return {str(name): value for name, value in raw.items()}
    if isinstance(raw, list):
        out = {}
        for index, item in enumerate(raw):
            if not isinstance(item, dict):
                continue
            rect = item.get('rect')
            if _parse_rect(rect) is None:
                continue
            out[str(item.get('name') or 'element_%d' % index)] = rect
        return out
    return None


def _collect_fonts(spec, layout_meta):
    values = _font_values(spec)
    for item in layout_meta.get('fonts') or []:
        if isinstance(item, str) and item.strip():
            values.append(item.strip().lower())
    for item in _element_dicts(layout_meta):
        name = item.get('font_name')
        if isinstance(name, str) and name.strip():
            values.append(name.strip().lower())
    return list(dict.fromkeys(values))


def _collect_font_sizes(spec, layout_meta):
    values = []
    for source in (spec.get('font_sizes_pt'), layout_meta.get('font_sizes_pt')):
        if isinstance(source, (list, tuple)):
            values.extend(float(v) for v in source if _is_number(v))
        elif _is_number(source):
            values.append(float(source))
    for item in _element_dicts(layout_meta):
        for key in ('font_size_pt', 'title_size_pt', 'item_size_pt'):
            if _is_number(item.get(key)):
                values.append(float(item[key]))
    return values


def _declared_frames(layout_meta):
    frames = layout_meta.get('frames')
    if isinstance(frames, list):
        return [f for f in frames if isinstance(f, dict)]
    built = []
    for item in _element_dicts(layout_meta):
        if item.get('kind') == 'map_frame':
            built.append({'name': item.get('name'), 'map': item.get('map')})
    return built if built else None


def _declared_scalebars(layout_meta):
    scalebars = layout_meta.get('scalebars')
    if isinstance(scalebars, list):
        return [f for f in scalebars if isinstance(f, dict)]
    built = []
    for item in _element_dicts(layout_meta):
        if item.get('kind') == 'scalebar':
            built.append(item)
    return built if built else None


def _declared_legends(layout_meta):
    legends = layout_meta.get('legends')
    if isinstance(legends, list):
        return [f for f in legends if isinstance(f, dict)]
    built = []
    for item in _element_dicts(layout_meta):
        if item.get('kind') == 'legend':
            built.append(item)
    return built if built else None


def _parse_rect(value):
    if isinstance(value, (list, tuple)) and len(value) == 4:
        if all(_is_number(part) for part in value):
            return tuple(float(part) for part in value)
        return None
    if isinstance(value, dict):
        x = value.get('x')
        y = value.get('y')
        width = value.get('w', value.get('width'))
        height = value.get('h', value.get('height'))
        if all(_is_number(part) for part in (x, y, width, height)):
            return float(x), float(y), float(width), float(height)
    return None


def _parse_page(value):
    if isinstance(value, (list, tuple)) and len(value) == 2:
        if all(_is_number(part) and part > 0 for part in value):
            return float(value[0]), float(value[1])
        return None
    if isinstance(value, dict):
        width = value.get('width', value.get('w'))
        height = value.get('height', value.get('h'))
        if _is_number(width) and _is_number(height) and width > 0 and height > 0:
            return float(width), float(height)
    return None


def _overlap_area(left, right):
    ax, ay, aw, ah = left
    bx, by, bw, bh = right
    width = min(ax + aw, bx + bw) - max(ax, bx)
    height = min(ay + ah, by + bh) - max(ay, by)
    if width <= _EPS or height <= _EPS:
        return 0.0
    return width * height


def _is_auxiliary(name):
    lowered = str(name).strip().lower()
    return any(token in lowered for token in _AUXILIARY_TOKENS)


def _check(rule, status, message, suggestion):
    if status not in _STATUSES:
        status = 'fail'
    return {
        'id': rule['id'],
        'name': rule['name'],
        'severity': rule['severity'],
        'status': status,
        'passed': status in ('pass', 'warn', 'not_applicable'),
        'message': message,
        'suggestion': suggestion,
    }


# ---------------------------------------------------------------------------
# the 24 rules
# ---------------------------------------------------------------------------

def _qa01(spec, layout_meta, profile):
    rule = QA_RULES[0]
    page = layout_meta.get('page_mm') or spec.get('page_mm')
    if page is None and _is_number(layout_meta.get('page_width_mm')):
        page = [layout_meta.get('page_width_mm'), layout_meta.get('page_height_mm', 0)]
    page_size = _parse_page(page) if page is not None else None
    target = (profile or {}).get('width_mm') or spec.get('target_width_mm')
    if page_size is None or not _is_number(target):
        missing = []
        if page_size is None:
            missing.append('page_mm')
        if not _is_number(target):
            missing.append('target_width_mm/profile.width_mm')
        return _check(rule, 'unknown', '缺少%s，无法核对最终图幅宽度。' % '、'.join(missing),
                      '传入页面尺寸与目标宽度（profile 或 target_width_mm）。')
    tol = (profile or {}).get('width_tolerance_mm', spec.get('width_tolerance_mm', 1.0))
    diff = abs(page_size[0] - float(target))
    if diff <= float(tol):
        return _check(rule, 'pass', '成品宽度 %.1f mm，与目标 %.1f mm 一致。'
                      % (page_size[0], float(target)), '保持成品宽度。')
    return _check(rule, 'fail', '成品宽度 %.1f mm，与目标 %.1f mm 相差 %.1f mm。'
                  % (page_size[0], float(target), diff),
                  '按目标期刊/学位论文版心设置页面宽度。')


def _qa02(spec, layout_meta, profile):
    rule = QA_RULES[1]
    floor = (profile or {}).get('min_font_pt') or spec.get('min_font_pt')
    if floor is None and isinstance((profile or {}).get('final_font_pt'), dict):
        values = [float(v) for v in profile['final_font_pt'].values() if _is_number(v)]
        if values:
            floor = min(values)
    if floor is None:
        floor = 7.0
    sizes = _collect_font_sizes(spec, layout_meta)
    if not sizes:
        return _check(rule, 'unknown', '未提供字号信息，无法核对印刷字号。',
                      '传入 font_sizes_pt 或 inspect_layout 元素字号。')
    below = sorted({s for s in sizes if s < float(floor) - 1e-9})
    if below:
        return _check(rule, 'fail', '存在小于 %.1f pt 的字号：%s。'
                      % (float(floor), '、'.join('%g' % s for s in below)),
                      '按成品尺寸把字号调到 ≥ %g pt。' % float(floor))
    return _check(rule, 'pass', '最小字号 %g pt，满足 ≥ %g pt。'
                  % (min(sizes), float(floor)), '保持字号不低于成品下限。')


def _qa03(spec, layout_meta, profile):
    rule = QA_RULES[2]
    fonts = _collect_fonts(spec, layout_meta)
    if not fonts:
        return _check(rule, 'unknown', '未提供字体信息，无法核验中英文字体规范。',
                      '补充 font/font_name，或传入布局元素字体。')
    english = bool(spec.get('english'))
    if english:
        for field, text in _iter_display_texts(spec):
            if _CJK_RE.search(text):
                return _check(rule, 'fail', '英文模式仍含中文字符：%s=%r。' % (field, text[:40]),
                              '英文模式标题、图例、类别与注记全部改为英文。')
        cjk = [font for font in fonts if any(token in font for token in _CJK_FONT_TOKENS)]
        if cjk:
            return _check(rule, 'fail', '英文模式使用了中文字体：%s。' % '、'.join(cjk),
                          '英文模式统一使用 Times New Roman 或 Latin 字体。')
        if all(any(token in font for token in _LATIN_FONT_TOKENS) for font in fonts):
            return _check(rule, 'pass', '英文模式字体符合 Latin/Times New Roman 规范。',
                          '保持字体一致。')
        return _check(rule, 'fail', '英文模式字体不在 Times New Roman/Latin 白名单：%s。'
                      % '、'.join(fonts), '统一改为 Times New Roman 或 Latin 字体。')
    has_chinese = any(any(token in font for token in _CHINESE_FONT_TOKENS) for font in fonts)
    unknown = [font for font in fonts
               if not any(token in font for token in _CHINESE_FONT_TOKENS)
               and not any(token in font for token in _LATIN_FONT_TOKENS)]
    if has_chinese and not unknown:
        return _check(rule, 'pass', '中文模式使用宋体/黑体等中文字体（可搭配 Latin 数字字体）。',
                      '保持中文字体一致。')
    if not has_chinese:
        return _check(rule, 'fail', '中文模式未使用宋体/黑体等中文字体：%s。' % '、'.join(fonts),
                      '中文正文推荐 SimSun（宋体），标题可用 SimHei（黑体）。')
    return _check(rule, 'fail', '中文模式存在无法识别的字体：%s。' % '、'.join(unknown),
                  '使用 SimSun/SimHei 与 Times New Roman 的组合。')


def _qa04(spec, layout_meta, profile):
    rule = QA_RULES[3]
    expected = (profile or {}).get('figure_title') or spec.get('expected_figure_title')
    actual = spec.get('figure_title') or layout_meta.get('figure_title')
    if expected is None:
        if actual is None:
            return _check(rule, 'unknown', '未提供图题位置要求，无法核对图题位置。',
                          '传入 profile（含 figure_title）或 expected_figure_title。')
        expected = actual
    if actual is None:
        return _check(rule, 'unknown', '未报告当前图题位置（figure_title）。',
                      '传入 figure_title=caption_below 或 in_layout。')
    if str(expected).lower() != str(actual).lower():
        return _check(rule, 'fail', '图题位置为 %s，与要求的 %s 不一致。' % (actual, expected),
                      '按目标刊稿约把图题放在图注（caption_below）或图内（in_layout）。')
    if str(actual).lower() == 'in_layout':
        title = _main_title(spec)
        if not _nonempty_text(title):
            return _check(rule, 'fail', '图内模式缺少图题文本。', '补充标题，或改为图注模式。')
        length = len(title.strip())
        if length > 120:
            return _check(rule, 'fail', '图题长度 %d 字符，存在溢出风险。' % length,
                          '压缩到 120 字符以内，或拆成主副标题。')
        if length > 80:
            return _check(rule, 'warn', '图题长度 %d 字符，建议检查版面宽度。' % length,
                          '确认图题未溢出。')
    return _check(rule, 'pass', '图题位置 %s 与要求一致。' % actual,
                  '保持图题位置一致。')


def _qa05(spec, layout_meta, profile):
    rule = QA_RULES[4]
    items = layout_meta.get('overflow_texts')
    if items is None:
        elements = _element_dicts(layout_meta)
        flagged = [item for item in elements if any(item.get(key) for key in _OVERFLOW_KEYS)]
        if flagged:
            items = [item.get('name') or 'text' for item in flagged]
    if items is None:
        return _check(rule, 'unknown', '未提供文字溢出信息（布局检视不返回 isOverflowing）。',
                      '在 ArcGIS Pro 中检查文字元素后传入 overflow_texts。')
    if items:
        return _check(rule, 'fail', '文字溢出：%s。' % '、'.join(str(x) for x in items[:6]),
                      '缩小字号/文本框或改短文本。')
    return _check(rule, 'pass', '未发现文字溢出。', '保持。')


def _qa06(spec, layout_meta, profile):
    rule = QA_RULES[5]
    items = layout_meta.get('legend_overflow')
    if items is None:
        legends = _declared_legends(layout_meta) or []
        flagged = [item for item in legends if any(item.get(key) for key in _OVERFLOW_KEYS)]
        if flagged:
            items = [item.get('name') or 'legend' for item in flagged]
    if items is None:
        return _check(rule, 'unknown', '未提供图例溢出信息。',
                      '在 ArcGIS Pro 中检查图例后传入 legend_overflow。')
    if items:
        return _check(rule, 'fail', '图例内容溢出：%s。' % '、'.join(str(x) for x in items[:6]),
                      '缩小图例字号、增加列数或调整图例框。')
    return _check(rule, 'pass', '未发现图例溢出。', '保持。')


def _qa07(spec, layout_meta, profile):
    rule = QA_RULES[6]
    page = layout_meta.get('page_mm')
    rects = _element_rects(layout_meta)
    if page is None:
        width = layout_meta.get('page_width_mm')
        height = layout_meta.get('page_height_mm')
        if _is_number(width) and _is_number(height):
            page = [width, height]
    if page is None or rects is None:
        return _check(rule, 'unknown', '未提供 page_mm 或 elements，无法核验元素边界。',
                      '传入页面尺寸与元素框（inspect_layout 可自动提供）。')
    page_size = _parse_page(page)
    if page_size is None:
        return _check(rule, 'fail', 'page_mm 格式无效：%r。' % (page,),
                      '提供 [width, height]。')
    page_width, page_height = page_size
    outside = []
    for name, value in rects.items():
        rect = _parse_rect(value)
        if rect is None:
            outside.append('%s(格式无效)' % name)
            continue
        x, y, width, height = rect
        if (x < -_EPS or y < -_EPS or width < 0 or height < 0
                or x + width > page_width + _EPS or y + height > page_height + _EPS):
            outside.append('%s%s' % (name, rect))
    if outside:
        return _check(rule, 'fail', '元素超出画幅：%s。' % '；'.join(outside[:6]),
                      '把元素移入 0..page_mm 范围。')
    return _check(rule, 'pass', '所有元素均在画面边界内。', '保持元素不越界。')


def _qa08(spec, layout_meta, profile):
    rule = QA_RULES[7]
    broken = layout_meta.get('broken_sources')
    if broken is None:
        broken = layout_meta.get('broken_layers')
    if broken is None:
        return _check(rule, 'unknown', '未提供断链检查结果，无法确认数据源。',
                      '运行 get_broken_layers 或经 academic_preflight 自动检查。')
    if isinstance(broken, dict):
        broken = broken.get('broken_layers', broken.get('items', []))
    if not isinstance(broken, (list, tuple)):
        return _check(rule, 'fail', 'broken_sources 格式无效：%r。' % (broken,),
                      '提供数据源名称列表。')
    if broken:
        names = []
        for item in broken:
            if isinstance(item, dict):
                names.append('/'.join(str(item.get(k)) for k in ('map', 'layer') if item.get(k)) or str(item))
            else:
                names.append(str(item))
        return _check(rule, 'fail', '数据源断链：%s。' % '；'.join(names[:6]),
                      '运行 repair_layer_source 或重新添加数据源。')
    return _check(rule, 'pass', '未发现断链数据源。', '保持。')


def _qa09(spec, layout_meta, profile):
    rule = QA_RULES[8]
    frames = _declared_frames(layout_meta)
    if frames is None:
        return _check(rule, 'unknown', '未提供地图框信息，无法核对地图框引用。',
                      '传入 inspect_layout 结果或 frames 列表。')
    if not frames:
        return _check(rule, 'fail', '布局中没有地图框。', '添加地图框并绑定地图。')
    bad = [str(frame.get('name') or frame.get('map') or 'map_frame')
           for frame in frames if not _nonempty_text(frame.get('map'))]
    if bad:
        return _check(rule, 'fail', '地图框未绑定地图：%s。' % '、'.join(bad[:6]),
                      '为每个地图框指定地图。')
    maps = ['%s→%s' % (frame.get('name'), frame.get('map')) for frame in frames]
    return _check(rule, 'pass', '地图框引用正常：%s。' % '、'.join(maps[:4]),
                  '保持地图框绑定。')


def _qa10(spec, layout_meta, profile):
    rule = QA_RULES[9]
    breaks = spec.get('breaks')
    if breaks is None:
        return _check(rule, 'not_applicable', '未提供分级断点，本规则不适用。', '无需处理。')
    if not isinstance(breaks, (list, tuple)) or len(breaks) < 2:
        return _check(rule, 'fail', 'breaks 必须为至少包含 2 个数值的序列。',
                      '提供递增的 breaks，例如 [0, 10, 100, 1000]。')
    if not all(_is_number(value) for value in breaks):
        return _check(rule, 'fail', 'breaks 中存在非数值或非有限值。',
                      '断点必须全部为有限数值。')
    if any(right <= left for left, right in zip(breaks, breaks[1:])):
        return _check(rule, 'fail', 'breaks 不是严格递增序列：%s。' % list(breaks),
                      '修正重复或逆序断点，确保严格递增。')
    expected = len(breaks) - 1
    labels = spec.get('class_labels')
    if labels is not None and (not isinstance(labels, (list, tuple)) or len(labels) != expected):
        return _check(rule, 'fail', 'class_labels 数量与分级数不一致（应为 %d）。' % expected,
                      '为每个区间提供一个标签。')
    colors = spec.get('colors')
    if colors is not None and (not isinstance(colors, (list, tuple)) or len(colors) != expected):
        return _check(rule, 'fail', 'colors 数量与分级数不一致（应为 %d）。' % expected,
                      '为每个区间提供一个 RGB 颜色。')
    if breaks[0] < 0 < breaks[-1] and not any(abs(value) <= 1e-12 for value in breaks):
        return _check(rule, 'fail', '断点跨零但缺少 0：%s。' % list(breaks),
                      '把 0 显式加入 breaks，保证正负值分属不同色级。')
    return _check(rule, 'pass', 'breaks 严格递增、分级数量匹配，跨零时包含 0。',
                  '保持断点与标签、颜色数量一致。')


def _qa11(spec, layout_meta, profile):
    rule = QA_RULES[10]
    expected = spec.get('symbol_labels') or layout_meta.get('symbol_labels')
    if expected is None:
        if isinstance(spec.get('unique_values'), (list, tuple)):
            expected = []
            for item in spec['unique_values']:
                if isinstance(item, (list, tuple)) and len(item) >= 2 and _nonempty_text(item[1]):
                    expected.append(item[1])
                elif isinstance(item, dict) and _nonempty_text(item.get('label')):
                    expected.append(item['label'])
        elif isinstance(spec.get('class_labels'), (list, tuple)):
            expected = list(spec['class_labels'])
    actual = layout_meta.get('legend_items')
    if actual is None:
        legends = _declared_legends(layout_meta)
        if legends:
            items = []
            for legend in legends:
                items.extend(legend.get('items') or [])
            actual = items if items else None
    if expected is None or actual is None:
        return _check(rule, 'unknown', '缺少图例条目或实际符号标签，无法核对二者是否对应。',
                      '传入 legend_items 与 symbol_labels/unique_values。')
    exp = {str(x).strip().lower() for x in expected if _nonempty_text(str(x))}
    got = {str(x).strip().lower() for x in actual if _nonempty_text(str(x))}
    extra = sorted(got - exp)
    miss = sorted(exp - got)
    if extra or miss:
        parts = []
        if miss:
            parts.append('图例缺少：%s' % '、'.join(miss[:6]))
        if extra:
            parts.append('图例多出：%s' % '、'.join(extra[:6]))
        return _check(rule, 'fail', '图例与符号不一致（%s）。' % '；'.join(parts),
                      '让图例条目与实际图层/分类一一对应。')
    return _check(rule, 'pass', '图例条目与实际符号一致。', '保持。')


def _qa12(spec, layout_meta, profile):
    rule = QA_RULES[11]
    problems = []
    expected = {}
    colors = spec.get('colors')
    if colors is not None:
        if not isinstance(colors, (list, tuple)):
            problems.append('colors 不是列表')
        else:
            for index, color in enumerate(colors):
                if not _valid_rgb(color):
                    problems.append('colors[%d]=%r' % (index, color))
    unique_values = spec.get('unique_values')
    if unique_values is not None:
        if not isinstance(unique_values, (list, tuple)):
            problems.append('unique_values 不是列表')
        else:
            for index, item in enumerate(unique_values):
                if isinstance(item, (list, tuple)) and len(item) >= 3:
                    label, rgb = item[1], item[2]
                elif isinstance(item, dict):
                    label, rgb = item.get('label'), item.get('rgb')
                else:
                    problems.append('unique_values[%d] 结构无效' % index)
                    continue
                if not _valid_rgb(rgb):
                    problems.append('unique_values[%d] RGB=%r' % (index, rgb))
                elif _nonempty_text(str(label)):
                    expected[str(label).strip().lower()] = tuple(rgb)
    if colors is not None and isinstance(spec.get('class_labels'), (list, tuple)):
        if len(spec['class_labels']) == len(colors):
            for label, rgb in zip(spec['class_labels'], colors):
                if _valid_rgb(rgb) and _nonempty_text(str(label)):
                    expected[str(label).strip().lower()] = tuple(rgb)
    if problems:
        return _check(rule, 'fail', '非法 RGB：%s。' % '；'.join(problems[:6]),
                      '每个颜色必须为 3 个 0..255 的整数通道。')
    actual = layout_meta.get('class_colors')
    if isinstance(actual, dict):
        actual = {str(k).strip().lower(): tuple(v) if isinstance(v, (list, tuple)) else v
                  for k, v in actual.items()}
    if expected and actual:
        mismatched = []
        for label, rgb in expected.items():
            got = actual.get(label)
            if got is None or tuple(got) != tuple(rgb):
                mismatched.append('%s 期望%s 实际%s' % (label, rgb, got))
        extra = sorted(set(actual) - set(expected))
        if mismatched or extra:
            parts = mismatched[:4]
            if extra:
                parts.append('多出类别：%s' % '、'.join(extra[:4]))
            return _check(rule, 'fail', '分类颜色与类别不一致：%s。' % '；'.join(parts),
                          '让每个类别的颜色与分类字典一致。')
        return _check(rule, 'pass', '分类颜色与类别一一对应。', '保持分类字典一致。')
    if not expected and not actual:
        return _check(rule, 'unknown', '未提供分类颜色信息，无法核对分类颜色。',
                      '传入 colors/unique_values 或布局分类颜色映射。')
    if expected and not actual:
        return _check(rule, 'unknown', 'RGB 合法，但未提供布局中的分类颜色映射（class_colors）。',
                      '传入 class_colors（label→RGB）或检查布局符号。')
    return _check(rule, 'unknown', '未提供期望的分类颜色映射，无法逐类核对。',
                  '传入 colors/unique_values/class_labels。')


def _qa13(spec, layout_meta, profile):
    rule = QA_RULES[12]
    unit = spec.get('unit') or layout_meta.get('unit')
    title = spec.get('legend_title') or layout_meta.get('legend_title')
    data_type = str(spec.get('data_type') or '').lower()
    if data_type in ('categorical', 'classes', 'landcover'):
        return _check(rule, 'not_applicable', '分类数据不需要量纲单位。', '无需处理。')
    generic = _nonempty_text(title) and str(title).strip() in ('值', 'Value', 'value')
    if generic:
        return _check(rule, 'fail', '图例标题只写「%s」，没有说明指标或单位。' % title,
                      '改为有含义的标题并带单位，如“高程 (m)”“水深 (m)”。')
    if unit is None:
        if _nonempty_text(title) and (re.search(r'[（(][^）)]+[）)]', title)
                                   or '/' in title):
            return _check(rule, 'pass', '图例标题含单位形态：%s。' % title,
                          '确认单位与数值精度一致。')
        if bool(spec.get('quantitative')):
            return _check(rule, 'unknown', '定量数据未提供单位，无法核对图例标题单位。',
                          '传入 unit 并在 legend_title 中写明单位。')
        return _check(rule, 'unknown', '未提供单位信息，无法判断是否需要单位。',
                      '传入 unit 或 data_type。')
    if not _nonempty_text(title):
        return _check(rule, 'unknown', '提供了单位但缺少图例标题，无法核对单位写法。',
                      '补充 legend_title。')
    if str(unit).lower() not in str(title).lower():
        return _check(rule, 'fail', '图例标题「%s」未包含单位「%s」。' % (title, unit),
                      '图例标题写成“指标 (单位)”或“指标/单位”。')
    labels = spec.get('class_labels')
    warn_msg = None
    if isinstance(labels, (list, tuple)) and len(labels) >= 2:
        decimals = set()
        numeric = True
        for label in labels:
            match = re.match(r'^\s*-?\d+(?:\.(\d+))?', str(label))
            if not match:
                numeric = False
                break
            decimals.add(len(match.group(1) or ''))
        if numeric and len(decimals) > 1:
            warn_msg = '分级标签小数位不一致：%s。' % '、'.join(str(x) for x in labels[:4])
    if warn_msg:
        return _check(rule, 'warn', '单位「%s」正确；%s' % (unit, warn_msg),
                      '统一同一组数值的小数位数。')
    return _check(rule, 'pass', '图例标题含单位「%s」。' % unit, '保持单位与数值精度一致。')


def _qa14(spec, layout_meta, profile):
    rule = QA_RULES[13]
    scalebars = _declared_scalebars(layout_meta)
    frames = _declared_frames(layout_meta)
    if scalebars is None or frames is None:
        return _check(rule, 'unknown', '缺少比例尺或地图框信息，无法核对比例尺引用。',
                      '传入 inspect_layout 结果或 scalebars/frames。')
    if not scalebars:
        return _check(rule, 'fail', '布局中没有比例尺。', '添加线段比例尺并绑定地图框。')
    frame_names = {str(frame.get('name')) for frame in frames if frame.get('name')}
    bad = []
    for bar in scalebars:
        ref = bar.get('map_frame')
        if not _nonempty_text(ref) or (frame_names and str(ref) not in frame_names):
            bad.append(str(bar.get('name') or 'scalebar'))
    if bad:
        return _check(rule, 'fail', '比例尺未绑定到有效地图框：%s。' % '、'.join(bad[:6]),
                      '让比例尺的 map_frame 指向现有地图框。')
    return _check(rule, 'pass', '比例尺与地图框对应正常。', '保持比例尺绑定。')


def _qa15(spec, layout_meta, profile):
    rule = QA_RULES[14]
    if spec.get('journal') is False:
        return _check(rule, 'not_applicable', '非期刊模式，本规则不适用。', '无需处理。')
    source = _first(spec, ('source_note', 'data_source', 'source')) or layout_meta.get('source_note')
    crs = _first(spec, ('crs_note', 'crs')) or layout_meta.get('crs_note')
    missing = []
    if not _nonempty_text(source):
        missing.append('数据来源')
    if not _nonempty_text(crs):
        missing.append('坐标系/投影注记')
    if missing:
        return _check(rule, 'fail', '缺少%s。' % '、'.join(missing),
                      '补充 source_note 与 crs_note（如 WKID 102012）。')
    return _check(rule, 'pass', '已包含数据来源与坐标系注记。', '保持注记完整。')


def _qa16(spec, layout_meta, profile):
    rule = QA_RULES[15]
    titles = spec.get('titles') or layout_meta.get('panel_headings')
    frames = _declared_frames(layout_meta)
    if titles is None:
        if frames is not None and len(frames) >= 2:
            return _check(rule, 'fail', '多面板布局缺少面板编号/标题。',
                          '为每个面板加 (a)(b)(c) 标题。')
        return _check(rule, 'unknown', '未提供面板标题，无法核对多面板编号。',
                      '传入 titles 或 inspect_layout 的文本元素。')
    if not isinstance(titles, (list, tuple)) or len(titles) < 2:
        return _check(rule, 'not_applicable', '单面板，无需多面板编号。', '无需处理。')
    expected = 'abcdefghijklmnopqrstuvwxyz'
    problems = []
    for index, title in enumerate(titles):
        match = _PANEL_PREFIX_RE.match(str(title))
        if not match or match.group(1).lower() != expected[index]:
            problems.append('第 %d 个面板「%s」缺少 (%s) 编号' % (index + 1, title, expected[index]))
    if problems:
        return _check(rule, 'fail', '；'.join(problems[:6]) + '。',
                      '按顺序给面板加 (a)(b)(c) 编号。')
    return _check(rule, 'pass', '面板编号 (a)(b)(c) 完整且顺序正确。', '保持。')


def _series_rule(spec, rule, fields, missing_message, fail_message, pass_message):
    series = spec.get('series')
    if not series or not isinstance(series, (list, tuple)) or len(series) < 2:
        return _check(rule, 'not_applicable', '不是系列图，本规则不适用。', '无需处理。')
    result = check_series_consistency(series, fields=fields)
    if result['missing_fields']:
        return _check(rule, 'unknown', missing_message + '（缺：%s）'
                      % '、'.join(item['field'] for item in result['missing_fields']),
                      '为每幅系列图提供完整的比较字段。')
    if result['differences']:
        first = result['differences'][0]
        return _check(rule, 'fail', fail_message + '（%s：%s 与 %s 不一致）'
                      % (first['field'], first['figure'], first['baseline_figure']),
                      '同组系列图锁定范围、断点、颜色与页面尺寸。')
    return _check(rule, 'pass', pass_message, '保持系列图一致。')


def _qa17(spec, layout_meta, profile):
    return _series_rule(spec, QA_RULES[16], ('extent',),
                        '系列图范围信息不完整，无法比较',
                        '系列图范围不一致', '系列图范围一致。')


def _qa18(spec, layout_meta, profile):
    return _series_rule(spec, QA_RULES[17], ('breaks', 'colors'),
                        '系列图断点/颜色信息不完整，无法比较',
                        '系列图断点或颜色不一致', '系列图断点与颜色一致。')


def _qa19(spec, layout_meta, profile):
    rule = QA_RULES[18]
    info = spec.get('compliance') or layout_meta.get('compliance')
    if not isinstance(info, dict) or not info.get('reviewed'):
        return _check(rule, 'manual', '数据来源与地图公开合规需人工复核（标准地图、南海诸岛/台湾岛、审图号）。',
                      '核对后传入 compliance={reviewed:true, ...}。')
    bad = [key for key in ('standard_map', 'south_china_sea', 'boundary_ok')
           if info.get(key) is False]
    if bad:
        return _check(rule, 'fail', '合规检查未通过：%s。' % '、'.join(bad),
                      '换用标准地图底图并完整表示南海诸岛、台湾岛等。')
    return _check(rule, 'pass', '已人工复核地图公开合规。', '保留核对记录。')


def _qa20(spec, layout_meta, profile):
    rule = QA_RULES[19]
    ratio = layout_meta.get('fill_ratio')
    if ratio is None:
        return _check(rule, 'unknown', '未提供 fill_ratio，无法核验研究区填充率。',
                      '传入 layout_meta.fill_ratio 后重试。')
    if not _is_number(ratio) or ratio < 0 or ratio > 1:
        return _check(rule, 'fail', 'fill_ratio 无效：%r。' % (ratio,),
                      '提供 0~1 之间的研究区填充率。')
    if ratio >= 0.75:
        return _check(rule, 'pass', '研究区填充率为 %.3f，满足 >= 0.75 规范。' % ratio,
                      '保持研究区充满图框。')
    return _check(rule, 'fail', '研究区填充率为 %.3f，低于 0.75。' % ratio,
                  '放大主图或裁剪外围空白，使填充率 >= 0.75。')


def _qa21(spec, layout_meta, profile):
    rule = QA_RULES[20]
    rects = _element_rects(layout_meta)
    ratio = layout_meta.get('overlap_ratio')
    if rects is None and ratio is None:
        return _check(rule, 'unknown', '未提供元素框或遮挡率，无法核验辅助元素遮挡。',
                      '传入 inspect_layout 结果或 overlap_ratio。')
    detail = []
    failed = False
    warned = False
    if rects is not None:
        collisions = []
        total = 0.0
        names = [name for name in rects if _is_auxiliary(name)]
        if not names:
            names = list(rects)
        for index, left_name in enumerate(names):
            for right_name in names[index + 1:]:
                left, right = _parse_rect(rects[left_name]), _parse_rect(rects[right_name])
                if left is None or right is None:
                    continue
                area = _overlap_area(left, right)
                if area > _EPS:
                    collisions.append('%s/%s=%.2fmm²' % (left_name, right_name, area))
                    total += area
        if collisions:
            failed = True
            detail.append('辅助元素重叠：%s；合计 %.2fmm²' % ('；'.join(collisions[:5]), total))
        else:
            detail.append('辅助元素两两不重叠')
    if ratio is not None:
        if not _is_number(ratio) or ratio < 0 or ratio > 1:
            return _check(rule, 'fail', 'overlap_ratio 无效：%r。' % (ratio,),
                          '提供 0~1 之间的遮挡率。')
        if ratio >= 0.15:
            failed = True
            detail.append('遮挡率 %.3f 达到 15%%' % ratio)
        elif ratio >= 0.05:
            warned = True
            detail.append('遮挡率 %.3f 处于 5%%~15%% 警告区间' % ratio)
        else:
            detail.append('遮挡率 %.3f 低于 5%%' % ratio)
    text = '；'.join(detail) + '。'
    if failed:
        return _check(rule, 'fail', text, '移动图例、区位图、比例尺、指北针或标题，避开主体。')
    if warned:
        return _check(rule, 'warn', text, '尽量把辅助元素移到主体研究区之外。')
    return _check(rule, 'pass', text, '保持辅助元素不压主体。')


def _qa22(spec, layout_meta, profile):
    rule = QA_RULES[21]
    colors = spec.get('colors')
    if colors is None and isinstance(spec.get('unique_values'), (list, tuple)):
        colors = [item[2] if isinstance(item, (list, tuple)) and len(item) >= 3
                  else (item.get('rgb') if isinstance(item, dict) else None)
                  for item in spec['unique_values']]
    if not colors or not isinstance(colors, (list, tuple)):
        return _check(rule, 'unknown', '未提供颜色列表，无法计算灰度可辨性。',
                      '传入 colors 或 unique_values。')
    valid = [tuple(c) for c in colors if _valid_rgb(c)]
    if len(valid) < 2:
        if not valid:
            return _check(rule, 'fail', '颜色列表中没有合法 RGB。', '提供 0..255 的 RGB。')
        return _check(rule, 'not_applicable', '只有一个颜色，无需比较。', '无需处理。')
    lum = [(0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0 for r, g, b in valid]
    weak = []
    for index in range(len(lum) - 1):
        gap = abs(lum[index + 1] - lum[index])
        if gap < 0.10:
            weak.append('第 %d/%d 级灰度差 %.2f' % (index + 1, index + 2, gap))
    if weak:
        return _check(rule, 'fail', '相邻色阶灰度差不足 10%%：%s。' % '；'.join(weak[:5]),
                      '拉开相邻等级明度差，或增加线型/点纹编码。')
    return _check(rule, 'pass', '相邻色阶灰度差均 ≥ 10%；色觉可辨性仍需看图确认。',
                  '用灰度预览和色盲检查复核。')


def _qa23(spec, layout_meta, profile):
    rule = QA_RULES[22]
    export = spec.get('export') if isinstance(spec.get('export'), dict) else {}
    fmt = export.get('format', spec.get('export_format'))
    dpi = export.get('dpi', spec.get('export_dpi'))
    effective = export.get('effective_dpi', spec.get('effective_dpi'))
    allowed = ((profile or {}).get('export') or {}).get('formats') or spec.get('allowed_formats')
    if not _nonempty_text(fmt):
        return _check(rule, 'unknown', '缺少导出格式（export.format）。',
                      '传入 export={format:"pdf", dpi:600} 等。')
    if allowed and str(fmt).lower() not in [str(x).lower() for x in allowed]:
        return _check(rule, 'fail', '导出格式 %s 不在允许列表 %s 中。' % (fmt, allowed),
                      '改用目标刊允许的格式。')
    if str(fmt).lower() in ('pdf', 'svg', 'eps'):
        return _check(rule, 'pass', '矢量格式 %s，不受导出 dpi 限制。' % fmt,
                      '确认 PDF 字体嵌入（QA24）。')
    if not _is_number(dpi):
        return _check(rule, 'unknown', '缺少导出分辨率（export_dpi/export.dpi），无法核对。',
                      '传入 export={format:"png", dpi:600} 等。')
    problems = []
    warns = []
    if dpi < 150:
        problems.append('导出分辨率 %g dpi 低于 150' % dpi)
    elif dpi < 300:
        warns.append('导出分辨率 %g dpi 低于 300' % dpi)
    if _is_number(effective):
        if effective < 150:
            problems.append('有效分辨率 %g dpi 低于 150（按最终放置尺寸）' % effective)
        elif effective < 300:
            warns.append('有效分辨率 %g dpi 低于 300（按最终放置尺寸）' % effective)
    text = '格式 %s，导出 %g dpi' % (fmt, dpi)
    if _is_number(effective):
        text += '，有效 %g dpi' % effective
    if problems:
        return _check(rule, 'fail', text + '；' + '；'.join(problems) + '。',
                      '提高导出/放置分辨率或改用矢量 PDF。')
    if warns:
        return _check(rule, 'warn', text + '；' + '；'.join(warns) + '。',
                      '正式出版建议 ≥ 300 dpi。')
    return _check(rule, 'pass', text + '。', '保持导出质量。')


def _qa24(spec, layout_meta, profile):
    rule = QA_RULES[23]
    export = spec.get('export') if isinstance(spec.get('export'), dict) else {}
    fmt = export.get('format', spec.get('export_format'))
    if not _nonempty_text(fmt):
        return _check(rule, 'unknown', '未提供导出格式，无法核对 PDF 字体。',
                      '传入 export.format。')
    if str(fmt).lower() != 'pdf':
        return _check(rule, 'not_applicable', '非 PDF 导出，本规则不适用。', '无需处理。')
    pdf = export.get('pdf') if isinstance(export.get('pdf'), dict) else {}
    embedded = pdf.get('fonts_embedded', export.get('pdf_fonts_embedded'))
    type3 = pdf.get('has_type3', export.get('pdf_has_type3'))
    if embedded is None and type3 is None:
        return _check(rule, 'unknown', '未提供 PDF 字体检查结果。',
                      '导出后检查 PDF 字体嵌入与 Type3。')
    if type3:
        return _check(rule, 'fail', 'PDF 含 Type3 字体（文字被位图化）。',
                      '导出时嵌入 TrueType 字体，避免 Type3。')
    if embedded is False:
        return _check(rule, 'fail', 'PDF 未嵌入字体。', '导出勾选嵌入字体或改用 TrueType 字体。')
    return _check(rule, 'pass', 'PDF 已嵌入字体且无 Type3。', '保持。')


_RULE_FUNCS = (
    _qa01, _qa02, _qa03, _qa04, _qa05, _qa06, _qa07, _qa08, _qa09, _qa10, _qa11, _qa12,
    _qa13, _qa14, _qa15, _qa16, _qa17, _qa18, _qa19, _qa20, _qa21, _qa22, _qa23, _qa24,
)


# ---------------------------------------------------------------------------
# series consistency
# ---------------------------------------------------------------------------

def _series_name(item, index):
    return str(item.get('name') or 'figure_%d' % (index + 1))


def _extract_extent(value):
    if isinstance(value, (list, tuple)) and len(value) == 4 and all(_is_number(v) for v in value):
        return tuple(float(v) for v in value)
    if isinstance(value, dict):
        keys = (('x_min', 'y_min', 'x_max', 'y_max'), ('xmin', 'ymin', 'xmax', 'ymax'),
                ('minx', 'miny', 'maxx', 'maxy'))
        for names in keys:
            vals = [value.get(k) for k in names]
            if all(_is_number(v) for v in vals):
                return tuple(float(v) for v in vals)
    return None


def _series_field_value(item, field):
    if not isinstance(item, dict):
        return None
    if field == 'extent':
        return _extract_extent(item.get('extent') or item.get('extents'))
    if field == 'page_mm':
        page = item.get('page_mm') or item.get('page')
        return _parse_page(page) if page is not None else None
    if field == 'breaks':
        breaks = item.get('breaks')
        if isinstance(breaks, (list, tuple)) and breaks and all(_is_number(v) for v in breaks):
            return tuple(float(v) for v in breaks)
        return None
    if field == 'colors':
        colors = item.get('colors')
        if isinstance(colors, (list, tuple)) and colors and all(_valid_rgb(c) for c in colors):
            return tuple(tuple(c) for c in colors)
        return None
    return None


def _series_value_equal(field, left, right):
    if field == 'colors':
        return left == right
    if field == 'page_mm':
        return all(abs(a - b) <= 0.5 for a, b in zip(left, right))
    if field == 'extent':
        return all(abs(a - b) <= 1e-6 * max(1.0, abs(a), abs(b)) for a, b in zip(left, right))
    if field == 'breaks':
        if len(left) != len(right):
            return False
        return all(abs(a - b) <= 1e-6 * max(1.0, abs(a), abs(b)) for a, b in zip(left, right))
    return left == right


_SERIES_FIELDS = ('page_mm', 'extent', 'breaks', 'colors')


def check_series_consistency(figures, fields=None):
    """Compare page size / extent / breaks / colours across a series of figures.

    Each figure is a dict with an optional ``name`` and any of ``page_mm``, ``extent``,
    ``breaks``, ``colors``.  Returns ``ok`` (no differences), ``complete`` (every figure had
    every compared field), ``differences``, ``missing_fields`` and ``compared``.
    """
    if not isinstance(figures, (list, tuple)) or len(figures) < 2:
        raise TypeError('figures must be a list of at least two dicts')
    selected = tuple(fields) if fields else _SERIES_FIELDS
    differences = []
    missing_fields = []
    compared = {}
    for field in selected:
        values = []
        lacking = []
        for index, item in enumerate(figures):
            name = _series_name(item, index) if isinstance(item, dict) else 'figure_%d' % (index + 1)
            value = _series_field_value(item, field)
            if value is None:
                lacking.append(name)
            else:
                values.append((name, value))
        if len(values) == 0:
            continue
        if lacking:
            missing_fields.append({'field': field, 'figures': lacking})
        if len(values) < 2:
            continue
        compared[field] = len(values)
        base_name, base_value = values[0]
        for name, value in values[1:]:
            if not _series_value_equal(field, base_value, value):
                differences.append({
                    'field': field,
                    'baseline_figure': base_name,
                    'baseline': list(base_value),
                    'figure': name,
                    'value': list(value),
                })
    return {
        'ok': not differences,
        'complete': not missing_fields,
        'differences': differences,
        'missing_fields': missing_fields,
        'compared': compared,
    }


# ---------------------------------------------------------------------------
# report assembly
# ---------------------------------------------------------------------------

def run_map_qa(spec, layout_meta=None, profile=None):
    """Run the 24 academic cartography QA rules against a figure specification.

    Parameters
    ----------
    spec : dict
        Figure specification: title, english, fonts, breaks/class_labels/colors, unique_values,
        journal, source_note, crs_note, legend_title, unit, export_dpi, export, page_mm,
        target_width_mm, titles, symbols, series, compliance ...
    layout_meta : dict | None
        Layout facts: page_mm, elements (inspect_layout list or {name: rect}), fill_ratio,
        overlap_ratio, font_sizes_pt, broken_sources, frames, scalebars, legends, class_colors,
        overflow_texts, legend_overflow ...
    profile : dict | None
        A publication profile (e.g. from publication-profiles.json): width_mm,
        final_font_pt, figure_title, export.formats ...

    Returns
    -------
    dict
        ``passed`` (no failed rule), ``complete`` (no unknown or manual rule), ``failed``,
        ``missing`` and ``manual`` (rule-id lists), counts per status, and ``checks``.
        There is no score.
    """
    if not isinstance(spec, dict):
        raise TypeError('spec must be a dict')
    if layout_meta is None:
        layout_meta = {}
    if not isinstance(layout_meta, dict):
        raise TypeError('layout_meta must be a dict or None')
    if profile is not None and not isinstance(profile, dict):
        raise TypeError('profile must be a dict or None')

    checks = [func(spec, layout_meta, profile) for func in _RULE_FUNCS]
    counts = {status: sum(1 for check in checks if check['status'] == status) for status in _STATUSES}
    failed = [check['id'] for check in checks if check['status'] == 'fail']
    missing = [check['id'] for check in checks if check['status'] == 'unknown']
    manual = [check['id'] for check in checks if check['status'] == 'manual']
    return {
        'passed': counts['fail'] == 0,
        'complete': counts['unknown'] == 0 and counts['manual'] == 0,
        'pass_count': counts['pass'],
        'warn_count': counts['warn'],
        'fail_count': counts['fail'],
        'unknown_count': counts['unknown'],
        'not_applicable_count': counts['not_applicable'],
        'manual_count': counts['manual'],
        'failed': failed,
        'missing': missing,
        'manual': manual,
        'checks': checks,
    }


def _escape_cell(value):
    text = str(value).replace('\r', ' ').replace('\n', '<br>')
    return text.replace('|', '\\|')


def format_qa_markdown(report):
    """Render a :func:`run_map_qa` report as a Markdown verification table."""
    if not isinstance(report, dict) or 'checks' not in report:
        raise TypeError('report must be a dict returned by run_map_qa')
    status_text = {'pass': '通过', 'warn': '警告', 'fail': '未通过', 'unknown': '未检查',
                   'not_applicable': '不适用', 'manual': '人工复核'}
    severity_text = {'error': '错误', 'warning': '警告'}
    if report.get('passed'):
        overall = '通过' if report.get('complete') else '通过（仍有未检查/人工复核项）'
    else:
        overall = '未通过'
    lines = [
        '# 学术制图规范 QA 报告',
        '',
        '- 总体结果：%s' % overall,
        '- 统计：通过 %d，警告 %d，未通过 %d，未检查 %d，不适用 %d，人工复核 %d' % (
            int(report.get('pass_count', 0)),
            int(report.get('warn_count', 0)),
            int(report.get('fail_count', 0)),
            int(report.get('unknown_count', 0)),
            int(report.get('not_applicable_count', 0)),
            int(report.get('manual_count', 0)),
        ),
    ]
    if report.get('failed'):
        lines.append('- 未通过：%s' % ', '.join(str(item) for item in report['failed']))
    if report.get('missing'):
        lines.append('- 缺数据（未检查）：%s' % ', '.join(str(item) for item in report['missing']))
    if report.get('manual'):
        lines.append('- 需人工复核：%s' % ', '.join(str(item) for item in report['manual']))
    lines += [
        '',
        '| 规则ID | 规则名称 | 严重级别 | 状态 | 说明 | 建议 |',
        '| --- | --- | --- | --- | --- | --- |',
    ]
    for check in report['checks']:
        status = check.get('status') or ('pass' if check.get('passed') else 'fail')
        lines.append('| %s | %s | %s | %s | %s | %s |' % (
            _escape_cell(check.get('id', '')),
            _escape_cell(check.get('name', '')),
            _escape_cell(severity_text.get(check.get('severity'), check.get('severity', ''))),
            _escape_cell(status_text.get(status, status)),
            _escape_cell(check.get('message', '')),
            _escape_cell(check.get('suggestion', '')),
        ))
    return '\n'.join(lines) + '\n'

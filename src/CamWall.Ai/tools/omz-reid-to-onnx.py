# Converts an OpenVINO IR (v11) person re-identification model (Open Model Zoo person-reidentification-retail-02xx)
# to ONNX. Only the operations these models use are handled.
import sys, numpy as np, xml.etree.ElementTree as ET, onnx
from onnx import helper, numpy_helper, TensorProto
xmlp, binp, outp = sys.argv[1], sys.argv[2], sys.argv[3]
root = ET.parse(xmlp).getroot(); blob = open(binp, 'rb').read()
layers = {l.get('id'): l for l in root.find('layers')}
src = {}
for e in root.find('edges'): src[(e.get('to-layer'), e.get('to-port'))] = (e.get('from-layer'), e.get('from-port'))
ET_ = {'f32': np.float32, 'i64': np.int64, 'i32': np.int32}
def ints(s): return [int(x) for x in s.split(',')] if s else []
def kids(l, tag): x = l.find(tag); return list(x) if x is not None else []
def inputs(l): return sorted(kids(l, 'input'), key=lambda p: int(p.get('id')))
def outdims(l, port=None):
    ps = list(l.find('output')); p = ps[0] if port is None else [x for x in ps if x.get('id') == port][0]
    return [int(d.text) for d in p.findall('dim')]
consts = {}
for lid, l in layers.items():
    if l.get('type') == 'Const':
        d = l.find('data'); dt = ET_[d.get('element_type')]
        shp = ints(d.get('shape')); off, size = int(d.get('offset')), int(d.get('size'))
        consts[lid] = np.frombuffer(blob[off:off+size], dtype=dt).reshape(shp) if shp else np.frombuffer(blob[off:off+size], dtype=dt).reshape(())
nodes, inits, done = [], [], set()
def name(lid, port): return 'L%s_%s' % (lid, port)
def inp(l, i):
    p = inputs(l)[i]; fl, fp = src[(l.get('id'), p.get('id'))]
    if fl in consts and fl not in done:
        inits.append(numpy_helper.from_array(consts[fl], name(fl, fp))); done.add(fl)
    return name(fl, fp)
def cin(l, i):
    p = inputs(l)[i]; fl, fp = src[(l.get('id'), p.get('id'))]; return consts.get(fl)
def addconst(arr, nm):
    inits.append(numpy_helper.from_array(arr, nm)); return nm
graph_in, graph_out = [], []
order = sorted(layers.keys(), key=int)
for lid in order:
    l = layers[lid]; t = l.get('type'); d = l.find('data'); a = d.attrib if d is not None else {}
    out = [name(lid, p.get('id')) for p in kids(l, 'output')]
    o = out[0] if out else None
    if t == 'Const': continue
    if t == 'Parameter':
        shp = ints(a['shape']); graph_in.append(helper.make_tensor_value_info(o, TensorProto.FLOAT, ['N'] + shp[1:])); continue
    if t == 'Result':
        graph_out.append(helper.make_tensor_value_info(inp(l, 0), TensorProto.FLOAT, ['N'] + [int(x.text) for x in inputs(l)[0].findall('dim')][1:])); continue
    if t in ('Convolution', 'GroupConvolution'):
        w = cin(l, 1); g = 1
        if t == 'GroupConvolution': g = w.shape[0]; w = w.reshape((w.shape[0]*w.shape[1],) + w.shape[2:])
        wn = addconst(w.astype(np.float32), o + '_w')
        nodes.append(helper.make_node('Conv', [inp(l, 0), wn], [o], group=g, strides=ints(a['strides']), dilations=ints(a['dilations']),
            pads=ints(a['pads_begin']) + ints(a['pads_end']), kernel_shape=list(w.shape[2:])))
    elif t in ('Add', 'Multiply', 'Subtract'):
        nodes.append(helper.make_node({'Add': 'Add', 'Multiply': 'Mul', 'Subtract': 'Sub'}[t], [inp(l, 0), inp(l, 1)], [o]))
    elif t in ('ReLU', 'Sigmoid'):
        nodes.append(helper.make_node({'ReLU': 'Relu', 'Sigmoid': 'Sigmoid'}[t], [inp(l, 0)], [o]))
    elif t == 'PReLU':
        s = cin(l, 1); rank = len(outdims(l))
        if s is not None and s.ndim == 1 and rank == 4 and s.size > 1: s = s.reshape(-1, 1, 1)
        nodes.append(helper.make_node('PRelu', [inp(l, 0), addconst(s.astype(np.float32), o + '_s')], [o]))
    elif t in ('AvgPool', 'MaxPool'):
        kw = dict(kernel_shape=ints(a['kernel']), strides=ints(a['strides']), pads=ints(a['pads_begin']) + ints(a['pads_end']), ceil_mode=1 if a.get('rounding_type') == 'ceil' else 0)
        if t == 'AvgPool': nodes.append(helper.make_node('AveragePool', [inp(l, 0)], [o], count_include_pad=0 if a.get('exclude-pad') == 'true' else 1, **kw))
        else: nodes.append(helper.make_node('MaxPool', [inp(l, 0)], [o], **kw))
    elif t == 'ReduceMean':
        nodes.append(helper.make_node('ReduceMean', [inp(l, 0)], [o], axes=[int(x) for x in np.atleast_1d(cin(l, 1))], keepdims=1 if a.get('keep_dims') == 'true' else 0))
    elif t == 'MVN':
        axes = [int(x) for x in np.atleast_1d(cin(l, 1))]; x = inp(l, 0); eps = float(a['eps'])
        assert a.get('normalize_variance') == 'true' and a.get('eps_mode') == 'INSIDE_SQRT'
        nodes += [helper.make_node('ReduceMean', [x], [o + '_m'], axes=axes, keepdims=1),
                  helper.make_node('Sub', [x, o + '_m'], [o + '_d']),
                  helper.make_node('Mul', [o + '_d', o + '_d'], [o + '_d2']),
                  helper.make_node('ReduceMean', [o + '_d2'], [o + '_v'], axes=axes, keepdims=1),
                  helper.make_node('Add', [o + '_v', addconst(np.array(eps, np.float32), o + '_eps')], [o + '_ve']),
                  helper.make_node('Sqrt', [o + '_ve'], [o + '_sd']),
                  helper.make_node('Div', [o + '_d', o + '_sd'], [o])]
    elif t == 'MatMul':
        b = cin(l, 1)
        if b is not None:
            if a.get('transpose_b') == 'true': b = b.T
            nodes.append(helper.make_node('MatMul', [inp(l, 0), addconst(np.ascontiguousarray(b).astype(np.float32), o + '_b')], [o]))
        else:
            assert a.get('transpose_b') != 'true'; nodes.append(helper.make_node('MatMul', [inp(l, 0), inp(l, 1)], [o]))
    elif t == 'ShapeOf': nodes.append(helper.make_node('Shape', [inp(l, 0)], [o]))
    elif t == 'Gather':
        ax = int(np.atleast_1d(cin(l, 2))[0]); idx = cin(l, 1)
        nodes.append(helper.make_node('Gather', [inp(l, 0), addconst(idx.astype(np.int64), o + '_i')], [o], axis=ax))
    elif t == 'Concat':
        n = len(inputs(l)); ins = []
        for i in range(n):
            c = cin(l, i); ins.append(addconst(c.astype(np.int64), o + '_c%d' % i) if c is not None else inp(l, i))
        nodes.append(helper.make_node('Concat', ins, [o], axis=int(a['axis'])))
    elif t == 'Reshape':
        c = cin(l, 1); sh = addconst(c.astype(np.int64), o + '_s') if c is not None else inp(l, 1)
        assert a.get('special_zero') == 'true'
        nodes.append(helper.make_node('Reshape', [inp(l, 0), sh], [o]))
    else: raise Exception('unsupported ' + t)
g = helper.make_graph(nodes, 'reid', graph_in, graph_out, inits)
m = helper.make_model(g, opset_imports=[helper.make_opsetid('', 17)], producer_name='CamWall ir2onnx')
m.ir_version = 8
onnx.checker.check_model(m); onnx.save(m, outp); print('ok', len(nodes), 'nodes')

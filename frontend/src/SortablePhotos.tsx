import { useState, type ReactNode } from 'react';
import { closestCenter, DndContext, DragOverlay, KeyboardSensor, PointerSensor, useSensor, useSensors } from '@dnd-kit/core';
import { arrayMove, SortableContext, sortableKeyboardCoordinates, useSortable, verticalListSortingStrategy } from '@dnd-kit/sortable';
import { CSS } from '@dnd-kit/utilities';
import { GripVertical, Trash2 } from 'lucide-react';
import { IconButton } from './ui';
import s from './ReceiptPhotoImport.module.css';

type PhotoProps = { id: string; index: number; disabled: boolean; onRemove: () => void; children: ReactNode };

function SortablePhoto({ id, index, disabled, onRemove, children }: PhotoProps) {
  const { attributes, listeners, setNodeRef, setActivatorNodeRef, transform, transition, isDragging } = useSortable({ id, disabled });
  return <li ref={setNodeRef} className={s.photo} data-placeholder={isDragging}
    style={{ transform: CSS.Transform.toString(transform), transition }}>
    {children}
    <IconButton label={`Удалить фото ${index + 1}`} disabled={disabled} onClick={onRemove}><Trash2 /></IconButton>
    <button type="button" ref={setActivatorNodeRef} className={s.handle} {...attributes} {...listeners}
      disabled={disabled} aria-label={`Переместить фото ${index + 1}`}><GripVertical /></button>
  </li>;
}

export function SortablePhotos<T extends { id: string }>({ photos, locked, renderPhoto, onChange, onRemove }: {
  photos: T[]; locked: boolean; renderPhoto: (photo: T, index: number, overlay?: boolean) => ReactNode;
  onChange: (photos: T[]) => void; onRemove: (photo: T) => void;
}) {
  const [active, setActive] = useState<string | null>(null);
  const sensors = useSensors(useSensor(PointerSensor, { activationConstraint: { distance: 5 } }),
    useSensor(KeyboardSensor, { coordinateGetter: sortableKeyboardCoordinates }));
  const position = (id: string | number) => photos.findIndex(photo => photo.id === id);
  const activeIndex = active === null ? -1 : position(active);
  return <DndContext id="photo-sort" sensors={sensors} collisionDetection={closestCenter}
    accessibility={{
      screenReaderInstructions: { draggable: 'Нажмите пробел, перемещайте фото стрелками, затем нажмите пробел ещё раз. Escape отменяет перенос.' },
      announcements: {
        onDragStart: ({ active }) => `Перемещаем фото ${position(active.id) + 1}.`,
        onDragOver: ({ over }) => over ? `Место ${position(over.id) + 1}.` : '',
        onDragEnd: ({ over }) => over ? `Фото на месте ${position(over.id) + 1}.` : 'Перенос отменён.',
        onDragCancel: () => 'Перенос отменён.',
      },
    }}
    onDragStart={({ active }) => setActive(String(active.id))}
    onDragCancel={() => setActive(null)}
    onDragEnd={({ active, over }) => {
      setActive(null);
      if (!over || active.id === over.id) return;
      const from = position(active.id);
      const to = position(over.id);
      if (from >= 0 && to >= 0) onChange(arrayMove(photos, from, to));
    }}>
    <SortableContext items={photos.map(photo => photo.id)} strategy={verticalListSortingStrategy}>
      <ol className={s.photos} aria-label="Снимки по порядку">{photos.map((photo, index) =>
        <SortablePhoto key={photo.id} id={photo.id} index={index} disabled={locked} onRemove={() => onRemove(photo)}>
          {renderPhoto(photo, index)}
        </SortablePhoto>)}</ol>
    </SortableContext>
    <DragOverlay dropAnimation={null}>{activeIndex >= 0 && <div className={`${s.photo} ${s.lifted}`} aria-hidden="true">
      {renderPhoto(photos[activeIndex], activeIndex, true)}
      <span className={s.handle}><Trash2 /></span><span className={s.handle}><GripVertical /></span>
    </div>}</DragOverlay>
  </DndContext>;
}
